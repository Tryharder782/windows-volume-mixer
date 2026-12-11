using System.Threading;
using System.Windows;
using System.Windows.Threading;
using VolumeMixer.Services;
using VolumeMixer.Sync;
using VolumeMixer.Views;

namespace VolumeMixer;

public partial class App : System.Windows.Application
{
    private readonly string _desktopName = Win32Interop.GetCurrentDesktopName();
    private string MutexName => $"VolumeMixer_SingleInstance_{_desktopName}";
    private string ShowEventName => $"VolumeMixer_ShowFlyout_{_desktopName}";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWaitHandle;
    private SettingsService? _settingsService;
    private VolumeStoreService? _volumeStore;
    private AudioService? _audioService;
    private AudioDeviceService? _audioDevices;
    private AudioAutoSwitchService? _autoSwitchService;
    private SyncStateService? _syncState;
    private SyncDeviceManager? _syncDevices;
    private AudioSyncEngine? _syncEngine;
    private TabWebSocketServer? _tabServer;
    private HotkeyService? _hotkeyService;
    private TrayService? _trayService;
    private FlyoutWindow? _flyoutWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, MutexName, out bool isNew);
        if (!isNew)
        {
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existingEvent))
            {
                using (existingEvent)
                {
                    existingEvent.Set();
                }
            }
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        SessionEnding += OnSessionEnding;

        _settingsService = new SettingsService();
        Loc.Instance.SetLanguage(_settingsService.Current.Language);
        _volumeStore = new VolumeStoreService();
        _audioService = new AudioService(_volumeStore);
        _audioDevices = new AudioDeviceService(_settingsService);

        _syncState = new SyncStateService();
        string? hsOutId = _settingsService.Current.AudioProfiles.HeadsetOutputId;
        if (!string.IsNullOrWhiteSpace(hsOutId))
        {
            var sp = _syncState.TryGetSpeakerProfile(hsOutId);
            if (sp != null)
            {
                _audioDevices.SeedNameHintIfMissing(hsOutId, sp.LastKnownName);
            }
        }
        _audioDevices.RestoreProfileOnStartup();

        _syncDevices = new SyncDeviceManager();
        if (_syncState.Config.Recovery.WasSwitched)
        {
            _syncDevices.RestoreAudioRouting(
                _syncState.Config.Recovery,
                _syncState.Config.PcDeviceId,
                out _,
                out _);
            _syncState.ClearRecoveryFlag();
        }
        _syncDevices.EnsureDefaultIsNotVirtual(_syncState.Config.PcDeviceId, out _);

        _syncEngine = new AudioSyncEngine(_syncDevices, _syncState);
        _autoSwitchService = new AudioAutoSwitchService(_audioDevices, _settingsService, _syncEngine);

        _tabServer = new TabWebSocketServer(_settingsService.Current.WebSocketPort);
        _tabServer.Start();

        _flyoutWindow = new FlyoutWindow(
            _audioService,
            _audioDevices,
            _tabServer,
            _settingsService,
            _syncState,
            _syncDevices,
            _syncEngine);

        _hotkeyService = new HotkeyService();
        _hotkeyService.ApplySettings(_settingsService.Current);
        _hotkeyService.ToggleMixerPressed += () => _flyoutWindow.ToggleAnimated();
        _hotkeyService.MasterMutePressed += () => _audioService.ToggleMasterMute();
        _hotkeyService.ActiveWindowMutePressed += () =>
        {
            int pid = Win32Interop.GetForegroundProcessId();
            _audioService.ToggleProcessMute(pid);
        };
        _hotkeyService.ToggleSyncPressed += ToggleSyncFromOutside;

        _flyoutWindow.OnApplyHotkeys = () => _hotkeyService.ApplySettings(_settingsService.Current);

        _trayService = new TrayService();
        _trayService.ToggleRequested += () => _flyoutWindow.ToggleAnimated();
        _trayService.SyncRequested += () => _flyoutWindow.ShowAnimated("Sync");
        _trayService.ToggleSyncRequested += ToggleSyncFromOutside;
        _trayService.SettingsRequested += () => _flyoutWindow.ShowAnimated("Settings");
        _trayService.ExitRequested += () => Shutdown();

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _showWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            _showEvent,
            (_, _) => Dispatcher.BeginInvoke(() => _flyoutWindow.ShowAnimated("Mixer")),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        bool startInTray = e.Args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
        if (!startInTray)
        {
            _flyoutWindow.ShowAnimated("Mixer");
        }
    }

    private void ToggleSyncFromOutside()
    {
        if (_flyoutWindow is null || _syncEngine is null) return;

        bool wasRunning = _syncEngine.IsRunning;
        bool ok = _flyoutWindow.ToggleSyncFromExternal(out string message);
        if (!_flyoutWindow.IsVisible)
        {
            _trayService?.ShowBalloon(
                "Music Everywhere",
                message,
                ok ? System.Windows.Forms.ToolTipIcon.Info : System.Windows.Forms.ToolTipIcon.Warning);
        }
        else if (!wasRunning && !ok)
        {
            _flyoutWindow.ShowAnimated("Sync");
        }
    }

    private void EmergencyStopSync()
    {
        try
        {
            _syncEngine?.Stop();
        }
        catch
        {
            // Ignore shutdown races during crash/logoff cleanup.
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        EmergencyStopSync();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        EmergencyStopSync();
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        EmergencyStopSync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        EmergencyStopSync();
        _showWaitHandle?.Unregister(_showEvent);
        _showEvent?.Dispose();
        _trayService?.Dispose();
        _hotkeyService?.Dispose();
        _tabServer?.Dispose();
        _syncEngine?.Dispose();
        _syncDevices?.Dispose();
        _autoSwitchService?.Dispose();
        _audioDevices?.Dispose();
        _audioService?.Dispose();
        _volumeStore?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
