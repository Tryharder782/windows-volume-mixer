using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using VolumeMixer.Models;
using VolumeMixer.Services;
using VolumeMixer.Sync;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;

namespace VolumeMixer.Views;

public partial class FlyoutWindow : Window
{
    private readonly AudioService _audioService;
    private readonly AudioDeviceService _audioDevices;
    private readonly TabWebSocketServer _tabServer;
    private readonly SettingsService _settingsService;
    private readonly SyncStateService _syncState;
    private readonly SyncDeviceManager _syncDevices;
    private readonly AudioSyncEngine _syncEngine;
    private readonly DispatcherTimer _refreshTimer;

    private readonly ObservableCollection<AudioSessionItem> _appSessions = new();
    private readonly ObservableCollection<BrowserTabItem> _browserTabs = new();
    private readonly HashSet<string> _expandedTrackKeys = new(StringComparer.OrdinalIgnoreCase);

    private static readonly SolidColorBrush ProfileActiveBg = FreezeBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush ProfileIdleBg = FreezeBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BackdropActiveBg = FreezeBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BackdropIdleBg = FreezeBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private DateTime _lastTickUtc = DateTime.UtcNow;
    private bool _suppressMasterEvents;
    private bool _suppressDeviceComboEvents;
    private bool _isClosingAnimated;
    private string _activeView = "Mixer";
    private string? _recordingTarget;
    private IDisposable? _outsideClickHook;
    private int _openDropdownCount;
    private long _lastDropdownClosedTick;
    private int _profileSwitchSerial;
    private int _deviceCombosSerial;
    private (List<AudioEndpointOption> Outputs, List<AudioEndpointOption> Inputs)? _cachedEndpointsSnapshot;

    public Func<bool>? OnApplyHotkeys { get; set; }

    public FlyoutWindow(
        AudioService audioService,
        AudioDeviceService audioDevices,
        TabWebSocketServer tabServer,
        SettingsService settingsService,
        SyncStateService syncState,
        SyncDeviceManager syncDevices,
        AudioSyncEngine syncEngine)
    {
        InitializeComponent();

        _audioService = audioService;
        _audioDevices = audioDevices;
        _tabServer = tabServer;
        _settingsService = settingsService;
        _syncState = syncState;
        _syncDevices = syncDevices;
        _syncEngine = syncEngine;

        AppSessionsList.ItemsSource = _appSessions;
        BrowserTabsList.ItemsSource = _browserTabs;
        InitializeSyncUi();
        InitializeDropdownTracking();

        _audioDevices.ProfileChanged += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible)
                {
                    RefreshDevicesUi();
                    RefreshAudioState(lightweight: false);
                }
            });
        };

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        _refreshTimer.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;
            double dt = Math.Clamp((now - _lastTickUtc).TotalSeconds, 0, 2.0);
            _lastTickUtc = now;

            RefreshAudioState(lightweight: true);
            AdvanceExpandedTabTimelines(dt);
        };

        _audioService.MediaMetadataUpdated += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible)
                {
                    RefreshAudioState(lightweight: true);
                }
            });
        };

        _tabServer.TabsUpdated += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible)
                {
                    RefreshTabs();
                    UpdateExtensionStatus();
                }
            });
        };
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Win32Interop.SetNoActivateStyle(this, true);
        Win32Interop.ApplyWindows11Backdrop(this, _settingsService.Current.BackdropMode);
    }

    public void ToggleAnimated()
    {
        if (IsVisible && !_isClosingAnimated)
        {
            HideAnimated();
        }
        else
        {
            ShowAnimated("Mixer");
        }
    }

    public void ShowAnimated(string initialView = "Mixer")
    {
        _isClosingAnimated = false;
        UpdateWindowGeometry();

        SwitchToView(initialView, animate: false);

        RefreshAudioState(lightweight: false);
        RefreshDevicesUi();
        RefreshTabs();
        LoadSettingsUi();

        RootGrid.BeginAnimation(OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RootGrid.Opacity = 0;
        SlideTransform.Y = 18;
        WindowScale.ScaleX = 0.96;
        WindowScale.ScaleY = 0.96;

        Show();
        Win32Interop.SetNoActivateStyle(this, true);
        Win32Interop.ApplyWindows11Backdrop(this, _settingsService.Current.BackdropMode);
        Win32Interop.ShowTopmostNoActivate(this);

        _outsideClickHook?.Dispose();
        _outsideClickHook = Win32Interop.InstallOutsideClickHook(
            this,
            () =>
            {
                if (_recordingTarget == null && !IsDropdownInteractionActive())
                {
                    HideAnimated();
                }
            },
            shouldIgnoreClick: IsDropdownInteractionActive);

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(200);
        RootGrid.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, dur) { EasingFunction = ease });
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = ease });
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = ease });

        _lastTickUtc = DateTime.UtcNow;
        _refreshTimer.Start();
        UpdateSyncTelemetryTimerState();
    }

    public void HideAnimated()
    {
        if (!IsVisible || _isClosingAnimated) return;
        _isClosingAnimated = true;
        _recordingTarget = null;
        _refreshTimer.Stop();
        _syncTelemetryTimer?.Stop();
        _outsideClickHook?.Dispose();
        _outsideClickHook = null;

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var dur = TimeSpan.FromMilliseconds(140);
        var fadeOut = new DoubleAnimation(RootGrid.Opacity, 0, dur) { EasingFunction = ease };

        fadeOut.Completed += (_, _) =>
        {
            if (_isClosingAnimated)
            {
                Hide();
                _isClosingAnimated = false;
            }
        };

        RootGrid.BeginAnimation(OpacityProperty, fadeOut);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(SlideTransform.Y, 14, dur) { EasingFunction = ease });
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(WindowScale.ScaleX, 0.97, dur) { EasingFunction = ease });
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(WindowScale.ScaleY, 0.97, dur) { EasingFunction = ease });
    }

    private void UpdateWindowGeometry()
    {
        var wa = SystemParameters.WorkArea;
        double targetArea = wa.Width * wa.Height * 0.10;
        double width = Math.Clamp(Math.Sqrt(targetArea * 0.68), 340, 410);
        double height = Math.Clamp(targetArea / width, 450, 620);

        Width = Math.Round(width);
        Height = Math.Round(height);
        Left = wa.Right - Width - 12;
        Top = wa.Bottom - Height - 12;
    }

    private void RefreshAudioState(bool lightweight)
    {
        var snapshot = _audioService.GetSessionsSnapshot();

        _suppressMasterEvents = true;
        try
        {
            if (_activeView == "Mixer")
            {
                HeaderSubtitle.Text = _audioService.DeviceName;
            }
            if (!MasterSlider.IsMouseCaptureWithin)
            {
                MasterSlider.Value = _audioService.MasterVolume;
            }
            MasterMuteBtn.IsChecked = _audioService.MasterMuted;
            MasterMuteIcon.Text = _audioService.MasterMuted || _audioService.MasterVolume == 0 ? "🔇" : "🔊";
            MasterPercentText.Text = _audioService.MasterMuted ? "0%" : $"{(int)_audioService.MasterVolume}%";
        }
        finally
        {
            _suppressMasterEvents = false;
        }

        // Remove closed sessions
        var incomingIds = new HashSet<string>(snapshot.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
        for (int i = _appSessions.Count - 1; i >= 0; i--)
        {
            if (!incomingIds.Contains(_appSessions[i].Id))
            {
                _appSessions.RemoveAt(i);
            }
        }

        var now = DateTime.UtcNow;
        for (int i = 0; i < snapshot.Count; i++)
        {
            var incoming = snapshot[i];
            var existing = _appSessions.FirstOrDefault(x => string.Equals(x.Id, incoming.Id, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (!lightweight || (now - existing.LastUserEditUtc).TotalMilliseconds > 600)
                {
                    existing.UpdateFromSystem(incoming.Volume, incoming.IsMuted);
                }
                existing.DisplayName = incoming.DisplayName;
                if (existing.Icon == null && incoming.Icon != null)
                {
                    existing.Icon = incoming.Icon;
                }
                existing.CanControlPlayback = incoming.CanControlPlayback;
                existing.IsPlaying = incoming.IsPlaying;
                existing.CanPrev = incoming.CanPrev;
                existing.CanNext = incoming.CanNext;
                existing.MediaTitle = incoming.MediaTitle;
                existing.MediaArtist = incoming.MediaArtist;
                existing.MediaThumbnail = incoming.MediaThumbnail;
                existing.UpdateTimelineFromSource(
                    incoming.PositionSeconds,
                    incoming.DurationSeconds,
                    incoming.IsLive,
                    incoming.CanSeek);
                existing.IsExpanded = incoming.CanControlPlayback && _expandedTrackKeys.Contains(existing.TrackKey);
                existing.OnChanged = incoming.OnChanged;
                existing.OnTogglePlayPause = incoming.OnTogglePlayPause;
                existing.OnPrevious = incoming.OnPrevious;
                existing.OnNext = incoming.OnNext;
                existing.OnSeek = incoming.OnSeek;

                int currentIndex = _appSessions.IndexOf(existing);
                if (currentIndex != i && i < _appSessions.Count)
                {
                    _appSessions.Move(currentIndex, i);
                }
            }
            else
            {
                incoming.IsExpanded = incoming.CanControlPlayback && _expandedTrackKeys.Contains(incoming.TrackKey);
                _appSessions.Insert(Math.Min(i, _appSessions.Count), incoming);
            }
        }

        EmptyAppsText.Visibility = _appSessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshTabs()
    {
        var tabs = _tabServer.GetTabsSnapshot();

        // Remove closed tabs
        for (int i = _browserTabs.Count - 1; i >= 0; i--)
        {
            var cur = _browserTabs[i];
            if (!tabs.Any(t => t.TabId == cur.TabId && t.ClientId == cur.ClientId))
            {
                _browserTabs.RemoveAt(i);
            }
        }

        var now = DateTime.UtcNow;
        for (int i = 0; i < tabs.Count; i++)
        {
            var incoming = tabs[i];
            var existing = _browserTabs.FirstOrDefault(t => t.TabId == incoming.TabId && t.ClientId == incoming.ClientId);
            if (existing != null)
            {
                bool allowVolSync = (now - existing.LastUserEditUtc).TotalMilliseconds > 600;
                existing.UpdateFromExtension(
                    allowVolSync ? incoming.Volume : existing.Volume,
                    allowVolSync ? incoming.IsMuted : existing.IsMuted,
                    incoming.Title,
                    incoming.BrowserName,
                    incoming.IsAudible,
                    incoming.IsPlaying,
                    incoming.CanControlPlayback);
                existing.FavIconUrl = incoming.FavIconUrl;
                existing.ArtworkUrl = incoming.ArtworkUrl;
                if (incoming.Icon != null)
                {
                    existing.Icon = incoming.Icon;
                }
                if (incoming.MediaThumbnail != null)
                {
                    existing.MediaThumbnail = incoming.MediaThumbnail;
                }
                existing.MediaTitle = incoming.MediaTitle;
                existing.MediaArtist = incoming.MediaArtist;
                existing.CanPrev = incoming.CanPrev;
                existing.CanNext = incoming.CanNext;
                existing.UpdateTimelineFromSource(
                    incoming.PositionSeconds,
                    incoming.DurationSeconds,
                    incoming.IsLive,
                    incoming.CanSeek);
                existing.IsExpanded = incoming.CanControlPlayback && _expandedTrackKeys.Contains(existing.TrackKey);
                existing.OnChanged = incoming.OnChanged;
                existing.OnTogglePlayPause = incoming.OnTogglePlayPause;
                existing.OnPrevious = incoming.OnPrevious;
                existing.OnNext = incoming.OnNext;
                existing.OnSeek = incoming.OnSeek;

                int currentIndex = _browserTabs.IndexOf(existing);
                if (currentIndex != i && i < _browserTabs.Count)
                {
                    _browserTabs.Move(currentIndex, i);
                }
            }
            else
            {
                incoming.IsExpanded = incoming.CanControlPlayback && _expandedTrackKeys.Contains(incoming.TrackKey);
                _browserTabs.Insert(Math.Min(i, _browserTabs.Count), incoming);
            }
        }

        TabsSection.Visibility = _browserTabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AdvanceExpandedTabTimelines(double dt)
    {
        if (dt <= 0) return;
        var now = DateTime.UtcNow;
        foreach (var tab in _browserTabs)
        {
            if (tab.IsExpanded && tab.IsPlaying && tab.ShowTimeline && (now - tab.LastSeekUtc).TotalMilliseconds > 700)
            {
                tab.SetPositionWithoutSeek(tab.PositionSeconds + dt);
            }
        }
    }

    private void MasterSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressMasterEvents) return;
        double vol = Math.Round(e.NewValue);
        bool muted = MasterMuteBtn.IsChecked == true;
        _audioService.SetMasterVolume(vol, muted);
        MasterPercentText.Text = muted ? "0%" : $"{(int)vol}%";
        MasterMuteIcon.Text = muted || vol == 0 ? "🔇" : "🔊";
    }

    private void MasterMuteBtn_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressMasterEvents) return;
        bool muted = MasterMuteBtn.IsChecked == true;
        double vol = Math.Round(MasterSlider.Value);
        _audioService.SetMasterVolume(vol, muted);
        MasterPercentText.Text = muted ? "0%" : $"{(int)vol}%";
        MasterMuteIcon.Text = muted || vol == 0 ? "🔇" : "🔊";
    }

    private void VolumeSlider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is Slider slider)
        {
            double step = e.Delta > 0 ? 3 : -3;
            slider.Value = Math.Clamp(slider.Value + step, slider.Minimum, slider.Maximum);
            e.Handled = true;
        }
    }

    private void PlayPauseTrackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AudioTrackBase track })
        {
            track.OnTogglePlayPause?.Invoke();
        }
    }

    private void PrevTrackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AudioTrackBase track })
        {
            track.OnPrevious?.Invoke();
        }
    }

    private void NextTrackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AudioTrackBase track })
        {
            track.OnNext?.Invoke();
        }
    }

    private void ExpandMediaBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AudioTrackBase track })
        {
            bool next = !track.IsExpanded;
            track.IsExpanded = next;
            if (next)
                _expandedTrackKeys.Add(track.TrackKey);
            else
                _expandedTrackKeys.Remove(track.TrackKey);
        }
    }

    private void InitializeDropdownTracking()
    {
        System.Windows.Controls.ComboBox[] combos =
        [
            HeadsetOutputCombo,
            SpeakerOutputCombo,
            HeadsetMicCombo,
            DesktopMicCombo,
            SyncPcCombo,
            SyncBtCombo,
            SyncMicCombo,
            SyncBusCombo,
            SyncSafetyCombo
        ];

        foreach (var combo in combos)
        {
            combo.DropDownOpened += (_, _) => Interlocked.Increment(ref _openDropdownCount);
            combo.DropDownClosed += (_, _) =>
            {
                Volatile.Write(ref _lastDropdownClosedTick, Environment.TickCount64);
                int cur;
                do
                {
                    cur = Volatile.Read(ref _openDropdownCount);
                    if (cur <= 0) break;
                }
                while (Interlocked.CompareExchange(ref _openDropdownCount, cur - 1, cur) != cur);
            };
        }
    }

    private bool IsDropdownInteractionActive() =>
        Volatile.Read(ref _openDropdownCount) > 0
        || (Environment.TickCount64 - Volatile.Read(ref _lastDropdownClosedTick)) < 320
        || IsAnyDeviceDropdownOpen();

    private bool IsAnyDeviceDropdownOpen() =>
        HeadsetOutputCombo.IsDropDownOpen
        || SpeakerOutputCombo.IsDropDownOpen
        || HeadsetMicCombo.IsDropDownOpen
        || DesktopMicCombo.IsDropDownOpen
        || SyncPcCombo.IsDropDownOpen
        || SyncBtCombo.IsDropDownOpen
        || SyncMicCombo.IsDropDownOpen
        || SyncBusCombo.IsDropDownOpen
        || SyncSafetyCombo.IsDropDownOpen;

    private void RefreshDevicesUi(string? optimisticProfile = null)
    {
        bool hasProfiles = _audioDevices.HasAnyProfileConfigured;
        ProfileSwitchBar.Visibility = hasProfiles ? Visibility.Visible : Visibility.Collapsed;
        DevicesDrawerBtn.Visibility = hasProfiles ? Visibility.Visible : Visibility.Collapsed;
        HeadsetProfileBtn.Visibility = _audioDevices.HasHeadsetProfile ? Visibility.Visible : Visibility.Collapsed;
        SpeakersProfileBtn.Visibility = _audioDevices.HasSpeakersProfile ? Visibility.Visible : Visibility.Collapsed;

        string active = optimisticProfile ?? _audioDevices.ActiveProfile;
        bool isHeadset = string.Equals(active, "headset", StringComparison.OrdinalIgnoreCase);
        HeadsetProfileBtn.Background = isHeadset ? ProfileActiveBg : ProfileIdleBg;
        SpeakersProfileBtn.Background = !isHeadset ? ProfileActiveBg : ProfileIdleBg;

        if (DevicesDrawer.Visibility == Visibility.Visible)
        {
            OutputsList.ItemsSource = _audioDevices.GetProfileOutputs();
            InputsList.ItemsSource = _audioDevices.GetProfileInputs();
        }
    }

    private async void HeadsetProfileBtn_Click(object sender, RoutedEventArgs e)
    {
        int serial = ++_profileSwitchSerial;
        RefreshDevicesUi("headset");

        await Task.Run(() => _audioDevices.SwitchToHeadset(notify: false));

        if (serial != _profileSwitchSerial) return;
        RefreshDevicesUi();
        RefreshAudioState(lightweight: false);
    }

    private async void SpeakersProfileBtn_Click(object sender, RoutedEventArgs e)
    {
        int serial = ++_profileSwitchSerial;
        RefreshDevicesUi("speakers");

        await Task.Run(() => _audioDevices.SwitchToSpeakers(notify: false));

        if (serial != _profileSwitchSerial) return;
        RefreshDevicesUi();
        RefreshAudioState(lightweight: false);
    }

    private bool _devicesDrawerOpen;

    private void DevicesDrawerBtn_Click(object sender, RoutedEventArgs e)
    {
        _devicesDrawerOpen = !_devicesDrawerOpen;
        DevicesDrawerBtn.Content = Loc.Get(_devicesDrawerOpen ? "SplitExpanded" : "SplitCollapsed");

        if (_devicesDrawerOpen)
        {
            DevicesDrawer.Visibility = Visibility.Visible;
            RefreshDevicesUi();

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(190);
            DevicesDrawerScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(DevicesDrawerScale.ScaleY, 1, dur) { EasingFunction = ease });
            DevicesDrawer.BeginAnimation(OpacityProperty, new DoubleAnimation(DevicesDrawer.Opacity, 1, TimeSpan.FromMilliseconds(160)));
        }
        else
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var dur = TimeSpan.FromMilliseconds(140);
            var collapse = new DoubleAnimation(DevicesDrawerScale.ScaleY, 0, dur) { EasingFunction = ease };
            collapse.Completed += (_, _) =>
            {
                if (!_devicesDrawerOpen)
                {
                    DevicesDrawer.Visibility = Visibility.Collapsed;
                }
            };
            DevicesDrawerScale.BeginAnimation(ScaleTransform.ScaleYProperty, collapse);
            DevicesDrawer.BeginAnimation(OpacityProperty, new DoubleAnimation(DevicesDrawer.Opacity, 0, TimeSpan.FromMilliseconds(120)));
        }
    }

    private async void SelectOutputDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            int serial = ++_profileSwitchSerial;
            await Task.Run(() => _audioDevices.SetDefaultDevice(id, notify: false));
            if (serial != _profileSwitchSerial) return;
            RefreshDevicesUi();
            RefreshAudioState(lightweight: false);
        }
    }

    private async void SelectInputDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            int serial = ++_profileSwitchSerial;
            await Task.Run(() => _audioDevices.SetDefaultDevice(id, notify: false));
            if (serial != _profileSwitchSerial) return;
            RefreshDevicesUi();
        }
    }

    private void SyncNavBtn_Click(object sender, RoutedEventArgs e)
    {
        SwitchToView(_activeView == "Sync" ? "Mixer" : "Sync", animate: true);
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        SwitchToView(_activeView == "Settings" ? "Mixer" : "Settings", animate: true);
    }

    private void SwitchToView(string targetView, bool animate)
    {
        string previousView = _activeView;
        _activeView = targetView;
        _recordingTarget = null;

        MixerPanel.Visibility = targetView == "Mixer" ? Visibility.Visible : Visibility.Collapsed;
        SyncPanel.Visibility = targetView == "Sync" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = targetView == "Settings" ? Visibility.Visible : Visibility.Collapsed;

        switch (targetView)
        {
            case "Sync":
                HeaderTitle.Text = Loc.Get("HeaderSyncTitle");
                HeaderSubtitle.Text = Loc.Get("HeaderSyncSub");
                SyncNavIcon.Text = "←";
                SyncNavBtn.ToolTip = Loc.Get("TooltipBackToMixer");
                SettingsBtnIcon.Text = "⚙";
                SettingsBtn.ToolTip = Loc.Get("TooltipSettingsBtn");
                Dispatcher.BeginInvoke(DispatcherPriority.Background, RefreshSyncDevices);
                break;
            case "Settings":
                HeaderTitle.Text = Loc.Get("HeaderSettingsTitle");
                HeaderSubtitle.Text = Loc.Get("HeaderSettingsSub");
                SyncNavIcon.Text = "♫";
                SyncNavBtn.ToolTip = Loc.Get("TooltipSyncBtn");
                SettingsBtnIcon.Text = "←";
                SettingsBtn.ToolTip = Loc.Get("TooltipBackToMixer");
                LoadSettingsUi(reloadDeviceCombos: true);
                break;
            default:
                HeaderTitle.Text = Loc.Get("HeaderMixerTitle");
                HeaderSubtitle.Text = _audioService.DeviceName;
                SyncNavIcon.Text = "♫";
                SyncNavBtn.ToolTip = Loc.Get("TooltipSyncBtn");
                SettingsBtnIcon.Text = "⚙";
                SettingsBtn.ToolTip = Loc.Get("TooltipSettingsBtn");
                break;
        }

        var (activeEl, activeSlide) = targetView switch
        {
            "Sync" => ((UIElement)SyncPanel, SyncSlide),
            "Settings" => ((UIElement)SettingsPanel, SettingsSlide),
            _ => ((UIElement)MixerPanel, MixerSlide)
        };

        if (animate && !string.Equals(previousView, targetView, StringComparison.Ordinal))
        {
            double fromX = targetView == "Mixer" ? -18 : 18;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(180);
            activeEl.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            activeSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, 0, dur) { EasingFunction = ease });
        }
        else
        {
            activeEl.BeginAnimation(OpacityProperty, null);
            activeSlide.BeginAnimation(TranslateTransform.XProperty, null);
            activeEl.Opacity = 1;
            activeSlide.X = 0;
        }

        UpdateSyncTelemetryTimerState();
    }

    private void LoadSettingsUi(bool reloadDeviceCombos = false)
    {
        var s = _settingsService.Current;
        BindToggleBtn.Content = s.ToggleMixerHotkey.ToString();
        BindMasterMuteBtn.Content = s.MasterMuteHotkey.ToString();
        BindActiveMuteBtn.Content = s.ActiveWindowMuteHotkey.ToString();
        BindSyncHotkeyBtn.Content = s.ToggleSyncHotkey.ToString();
        StartupSwitch.IsChecked = s.RunAtStartup;
        _suppressDeviceComboEvents = true;
        try
        {
            AutoSwitchHeadsetCheck.IsChecked = s.AudioProfiles.AutoSwitchOnHeadsetPower;
        }
        finally
        {
            _suppressDeviceComboEvents = false;
        }

        bool isEn = Loc.IsEnglish;
        LangRuBtn.Background = !isEn ? BackdropActiveBg : BackdropIdleBg;
        LangEnBtn.Background = isEn ? BackdropActiveBg : BackdropIdleBg;

        bool isAcrylic = !string.Equals(s.BackdropMode, "Mica", StringComparison.OrdinalIgnoreCase);
        AcrylicBtn.Background = isAcrylic ? BackdropActiveBg : BackdropIdleBg;
        MicaBtn.Background = !isAcrylic ? BackdropActiveBg : BackdropIdleBg;

        if (_recordingTarget == null)
        {
            BindHintText.Text = Loc.Get("BindHintDefault");
        }
        CopyExtPathBtn.Content = Loc.Get("CopyExtPath");
        UpdateExtensionStatus();
        if (reloadDeviceCombos && _activeView == "Settings")
        {
            if (_cachedEndpointsSnapshot is { } cached)
            {
                ApplyDeviceProfileCombos(cached.Outputs, cached.Inputs);
            }
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _ = LoadDeviceProfileCombosAsync());
        }
    }

    private async Task LoadDeviceProfileCombosAsync()
    {
        int serial = ++_deviceCombosSerial;
        var snapshot = await Task.Run(() => _audioDevices.ResolveAndGetAllEndpoints(saveIfUpdated: true));
        if (serial != _deviceCombosSerial || _activeView != "Settings") return;

        _cachedEndpointsSnapshot = snapshot;
        ApplyDeviceProfileCombos(snapshot.Outputs, snapshot.Inputs);
    }

    private void ApplyDeviceProfileCombos(List<AudioEndpointOption> outputs, List<AudioEndpointOption> inputs)
    {
        var profiles = _settingsService.Current.AudioProfiles;

        _suppressDeviceComboEvents = true;
        try
        {
            PopulateDeviceCombo(HeadsetOutputCombo, outputs, profiles.HeadsetOutputId, profiles.HeadsetOutputName);
            PopulateDeviceCombo(SpeakerOutputCombo, outputs, profiles.SpeakerOutputId, profiles.SpeakerOutputName);
            PopulateDeviceCombo(HeadsetMicCombo, inputs, profiles.HeadsetMicId, profiles.HeadsetMicName);
            PopulateDeviceCombo(DesktopMicCombo, inputs, profiles.DesktopMicId, profiles.DesktopMicName);
        }
        finally
        {
            _suppressDeviceComboEvents = false;
        }
    }

    private static void PopulateDeviceCombo(
        System.Windows.Controls.ComboBox combo,
        List<AudioEndpointOption> devices,
        string? savedId,
        string? savedName)
    {
        var items = new List<AudioEndpointOption>(devices.Count + 2)
        {
            new() { Id = string.Empty, Name = Loc.Get("ComboNone") }
        };
        items.AddRange(devices);

        if (!string.IsNullOrWhiteSpace(savedId)
            && !devices.Any(d => string.Equals(d.Id, savedId, StringComparison.OrdinalIgnoreCase)))
        {
            string offlineLabel = string.IsNullOrWhiteSpace(savedName)
                ? Loc.Get("ComboOfflineUnknown")
                : Loc.Format("ComboOfflineNamedFmt", savedName);
            items.Add(new AudioEndpointOption { Id = savedId, Name = offlineLabel });
        }

        if (!IsSameOptionList(combo.ItemsSource as List<AudioEndpointOption>, items))
        {
            combo.ItemsSource = items;
        }

        string targetId = string.IsNullOrWhiteSpace(savedId) ? string.Empty : savedId;
        if (!string.Equals(combo.SelectedValue as string, targetId, StringComparison.Ordinal))
        {
            combo.SelectedValue = targetId;
        }
    }

    private static bool IsSameOptionList(List<AudioEndpointOption>? current, List<AudioEndpointOption> next)
    {
        if (current is null || current.Count != next.Count) return false;
        for (int i = 0; i < next.Count; i++)
        {
            if (!string.Equals(current[i].Id, next[i].Id, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(current[i].Name, next[i].Name, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private void RefreshDeviceCombosBtn_Click(object sender, RoutedEventArgs e)
    {
        _ = LoadDeviceProfileCombosAsync();
    }

    private void AutoSwitchHeadsetCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressDeviceComboEvents) return;
        _settingsService.Current.AudioProfiles.AutoSwitchOnHeadsetPower = AutoSwitchHeadsetCheck.IsChecked == true;
        _settingsService.Save();
    }

    private void DeviceProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDeviceComboEvents) return;

        var profiles = _settingsService.Current.AudioProfiles;
        var selected = (sender as System.Windows.Controls.ComboBox)?.SelectedItem as AudioEndpointOption;
        string? selectedId = NullIfEmpty(selected?.Id);
        string? selectedName = selectedId != null ? selected?.Name : null;

        if (sender == HeadsetOutputCombo)
        {
            profiles.HeadsetOutputId = selectedId;
            profiles.HeadsetOutputName = selectedName;
        }
        else if (sender == SpeakerOutputCombo)
        {
            profiles.SpeakerOutputId = selectedId;
            profiles.SpeakerOutputName = selectedName;
        }
        else if (sender == HeadsetMicCombo)
        {
            profiles.HeadsetMicId = selectedId;
            profiles.HeadsetMicName = selectedName;
        }
        else if (sender == DesktopMicCombo)
        {
            profiles.DesktopMicId = selectedId;
            profiles.DesktopMicName = selectedName;
        }

        _settingsService.Save();
        RefreshDevicesUi();
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private void UpdateExtensionStatus()
    {
        if (_tabServer.HasConnectedClients)
        {
            ExtStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58));
            ExtStatusText.Text = Loc.Get("ExtConnected");
        }
        else
        {
            ExtStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
            ExtStatusText.Text = Loc.Get("ExtWaiting");
        }
    }

    private void BindBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string target) return;

        LoadSettingsUi();
        _recordingTarget = target;
        btn.Content = Loc.Get("PressKeys");
        BindHintText.Text = Loc.Get("BindHintRecording");
        Win32Interop.SetNoActivateStyle(this, false);
        Activate();
    }

    private void ClearBindBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string target) return;

        var s = _settingsService.Current;
        if (target == "MasterMute") s.MasterMuteHotkey = new HotkeyBinding();
        else if (target == "ActiveMute") s.ActiveWindowMuteHotkey = new HotkeyBinding();
        else if (target == "ToggleSync") s.ToggleSyncHotkey = new HotkeyBinding();

        _settingsService.Save();
        OnApplyHotkeys?.Invoke();
        LoadSettingsUi();
    }

    private void LanguageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string lang }) return;
        _settingsService.Current.Language = lang;
        _settingsService.Save();
        Loc.Instance.SetLanguage(lang);

        if (_activeView == "Settings")
        {
            HeaderTitle.Text = Loc.Get("HeaderSettingsTitle");
            HeaderSubtitle.Text = Loc.Get("HeaderSettingsSub");
            SyncNavBtn.ToolTip = Loc.Get("TooltipSyncBtn");
            SettingsBtn.ToolTip = Loc.Get("TooltipBackToMixer");
        }

        DevicesDrawerBtn.Content = Loc.Get(_devicesDrawerOpen ? "SplitExpanded" : "SplitCollapsed");
        RefreshDevicesUi();
        RefreshAudioState(lightweight: true);
        RefreshSyncDynamicTexts();
        LoadSettingsUi(reloadDeviceCombos: true);
    }

    private void BackdropBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string mode) return;
        _settingsService.Current.BackdropMode = mode;
        _settingsService.Save();
        Win32Interop.ApplyWindows11Backdrop(this, mode);
        LoadSettingsUi();
    }

    private void StartupSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settingsService.Current.RunAtStartup = StartupSwitch.IsChecked == true;
        _settingsService.Save();
    }

    private void CopyExtPathBtn_Click(object sender, RoutedEventArgs e)
    {
        string baseDir = AppContext.BaseDirectory;
        string? extDir = FindExtensionDirectory(baseDir);
        if (extDir != null)
        {
            Clipboard.SetText(extDir);
            CopyExtPathBtn.Content = Loc.Get("CopyExtCopied");
        }
        else
        {
            CopyExtPathBtn.Content = Loc.Get("CopyExtMissing");
        }
    }

    private static string? FindExtensionDirectory(string startDir)
    {
        var dir = new DirectoryInfo(startDir);
        for (int i = 0; i < 9 && dir != null; i++)
        {
            string candidate = Path.Combine(dir.FullName, "VolumeMixer.Extension");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => HideAnimated();

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (_recordingTarget == null)
        {
            HideAnimated();
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_recordingTarget != null)
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (key == Key.Escape)
            {
                _recordingTarget = null;
                Win32Interop.SetNoActivateStyle(this, true);
                BindHintText.Text = Loc.Get("BindHintDefault");
                LoadSettingsUi();
                return;
            }

            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            {
                return;
            }

            uint mods = 0;
            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) mods |= 1;
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) mods |= 2;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) mods |= 4;
            if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) mods |= 8;

            bool isFunctionKey = key >= Key.F1 && key <= Key.F24;
            if (mods == 0 && !isFunctionKey)
            {
                BindHintText.Text = Loc.Get("BindHintNeedModifier");
                return;
            }

            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            var binding = new HotkeyBinding { Modifiers = mods, VirtualKey = vk };

            var s = _settingsService.Current;
            switch (_recordingTarget)
            {
                case "Toggle": s.ToggleMixerHotkey = binding; break;
                case "MasterMute": s.MasterMuteHotkey = binding; break;
                case "ActiveMute": s.ActiveWindowMuteHotkey = binding; break;
                case "ToggleSync": s.ToggleSyncHotkey = binding; break;
            }

            _recordingTarget = null;
            Win32Interop.SetNoActivateStyle(this, true);
            _settingsService.Save();
            bool registered = OnApplyHotkeys?.Invoke() ?? true;
            BindHintText.Text = registered
                ? Loc.Get("BindHintDefault")
                : Loc.Get("BindHintConflict");
            LoadSettingsUi();
            return;
        }

        if (e.Key == Key.Escape)
        {
            HideAnimated();
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _refreshTimer.Stop();
        DisposeSyncUi();
        _outsideClickHook?.Dispose();
        _outsideClickHook = null;
        base.OnClosed(e);
    }
}
