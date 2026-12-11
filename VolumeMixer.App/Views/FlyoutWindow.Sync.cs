using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using VolumeMixer.Services;
using VolumeMixer.Sync;
using Color = System.Windows.Media.Color;

namespace VolumeMixer.Views;

public partial class FlyoutWindow
{
    private DispatcherTimer? _syncTelemetryTimer;
    private DispatcherTimer? _syncDeviceDebounce;
    private DispatcherTimer? _syncProfileDebounce;
    private CancellationTokenSource? _calibrationCts;
    private bool _suppressSyncUiEvents;
    private bool _hasPendingSyncProfileSave;

    private void InitializeSyncUi()
    {
        _suppressSyncUiEvents = true;
        try
        {
            _syncTelemetryTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(33)
            };
            _syncTelemetryTimer.Tick += SyncTelemetryTimer_Tick;

            _syncDevices.DevicesChanged += OnSyncDevicesChangedFromAudioThread;

            var cfg = _syncState.Config;
            SyncDelaySlider.Value = Math.Clamp(cfg.DelayMs, -200, 500);
            SyncPcVolSlider.Value = Math.Clamp(cfg.PcVolume * 100.0, 0, 150);
            SyncBtVolSlider.Value = Math.Clamp(cfg.BtVolume * 100.0, 0, 150);
            SyncPcVolText.Text = $"{Math.Round(SyncPcVolSlider.Value)}%";
            SyncBtVolText.Text = $"{Math.Round(SyncBtVolSlider.Value)}%";
            UpdateSyncDelayLabels(SyncDelaySlider.Value);

            SyncAutoSwitchCheck.IsChecked = cfg.AutoSwitchDefaultDevice;
            SyncDirectMirrorCheck.IsChecked = cfg.DirectMirrorMode;

            foreach (ComboBoxItem item in SyncSafetyCombo.Items)
            {
                if (double.TryParse(item.Tag?.ToString(), out double val) &&
                    Math.Abs(val - cfg.SafetyBufferMs) < 0.5)
                {
                    SyncSafetyCombo.SelectedItem = item;
                    break;
                }
            }

            ApplyDirectMirrorUiState();
            RefreshSyncDevices();
            UpdateSyncRunningUiState(_syncEngine.IsRunning);
            SyncCalibrateText.Text = Loc.Get("CalibrateBtn");
        }
        finally
        {
            _suppressSyncUiEvents = false;
        }
    }

    private void DisposeSyncUi()
    {
        _syncTelemetryTimer?.Stop();
        _syncDeviceDebounce?.Stop();
        FlushPendingSyncProfileSave();
        _syncDevices.DevicesChanged -= OnSyncDevicesChangedFromAudioThread;
        _calibrationCts?.Cancel();
    }

    private void UpdateSyncTelemetryTimerState()
    {
        if (_syncTelemetryTimer is null) return;
        bool shouldRun = IsVisible && _activeView == "Sync" && _syncEngine.IsRunning;
        if (shouldRun && !_syncTelemetryTimer.IsEnabled)
        {
            _syncTelemetryTimer.Start();
        }
        else if (!shouldRun && _syncTelemetryTimer.IsEnabled)
        {
            _syncTelemetryTimer.Stop();
        }
    }

    private void OnSyncDevicesChangedFromAudioThread()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _syncDeviceDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _syncDeviceDebounce.Stop();
            _syncDeviceDebounce.Tick -= SyncDeviceDebounce_Tick;
            _syncDeviceDebounce.Tick += SyncDeviceDebounce_Tick;
            _syncDeviceDebounce.Start();
        });
    }

    private void SyncDeviceDebounce_Tick(object? sender, EventArgs e)
    {
        _syncDeviceDebounce?.Stop();
        if (IsVisible && _activeView == "Sync")
        {
            RefreshSyncDevices();
        }
    }

    private void RefreshSyncDevices()
    {
        bool prev = _suppressSyncUiEvents;
        _suppressSyncUiEvents = true;
        try
        {
            var renderDevices = _syncDevices.GetRenderDevices();
            var captureDevices = _syncDevices.GetCaptureDevices();

            var virtualBuses = renderDevices
                .Where(d => d.Category == AudioDeviceCategory.VirtualBus)
                .ToList();

            var pcCandidates = renderDevices
                .Where(d => d.Category != AudioDeviceCategory.VirtualBus)
                .ToList();

            var btCandidates = renderDevices
                .Where(d => d.Category != AudioDeviceCategory.VirtualBus)
                .OrderBy(d => d.Category switch
                {
                    AudioDeviceCategory.BluetoothStereo => 0,
                    AudioDeviceCategory.PhysicalSpeaker => 1,
                    AudioDeviceCategory.BluetoothHandsFree => 2,
                    _ => 3
                })
                .ThenBy(d => d.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            string? savedBusId = _syncState.Config.VirtualBusDeviceId ?? (SyncBusCombo.SelectedItem as AudioDeviceInfo)?.Id;
            string? savedPcId = _syncState.Config.PcDeviceId ?? (SyncPcCombo.SelectedItem as AudioDeviceInfo)?.Id;
            string? savedBtId = _syncState.Config.BtDeviceId ?? (SyncBtCombo.SelectedItem as AudioDeviceInfo)?.Id;
            string? savedMicId = _syncState.Config.MicDeviceId ?? (SyncMicCombo.SelectedItem as AudioDeviceInfo)?.Id;

            SyncBusCombo.ItemsSource = virtualBuses;
            var bestBus = virtualBuses.FirstOrDefault(d => string.Equals(d.Id, savedBusId, StringComparison.OrdinalIgnoreCase))
                          ?? _syncDevices.FindBestVirtualBus(virtualBuses);
            SyncBusCombo.SelectedItem = bestBus;

            SyncPcCombo.ItemsSource = pcCandidates;
            var selectedPc = pcCandidates.FirstOrDefault(d => string.Equals(d.Id, savedPcId, StringComparison.OrdinalIgnoreCase))
                             ?? SyncDeviceManager.FindRealtekOrDefaultSpeaker(pcCandidates)
                             ?? pcCandidates.FirstOrDefault(d => d.IsDefault && d.Category == AudioDeviceCategory.PhysicalSpeaker)
                             ?? pcCandidates.FirstOrDefault(d => d.Category == AudioDeviceCategory.PhysicalSpeaker)
                             ?? pcCandidates.FirstOrDefault();
            SyncPcCombo.SelectedItem = selectedPc;

            AudioDeviceInfo? selectedBt = null;
            if (!string.IsNullOrWhiteSpace(savedBtId))
            {
                selectedBt = btCandidates.FirstOrDefault(d => string.Equals(d.Id, savedBtId, StringComparison.OrdinalIgnoreCase));
                if (selectedBt is null)
                {
                    string offlineName = _syncState.Config.BtDeviceLastKnownName
                                         ?? _syncState.TryGetSpeakerProfile(savedBtId)?.LastKnownName
                                         ?? "Bluetooth-колонка";
                    selectedBt = new AudioDeviceInfo
                    {
                        Id = savedBtId,
                        FriendlyName = offlineName,
                        Category = AudioDeviceCategory.BluetoothStereo,
                        IsOffline = true
                    };
                    btCandidates.Insert(0, selectedBt);
                }
            }
            else
            {
                selectedBt = btCandidates.FirstOrDefault(d => d.Category == AudioDeviceCategory.BluetoothStereo && !string.Equals(d.Id, selectedPc?.Id, StringComparison.OrdinalIgnoreCase))
                             ?? btCandidates.FirstOrDefault(d => !string.Equals(d.Id, selectedPc?.Id, StringComparison.OrdinalIgnoreCase));
            }

            SyncBtCombo.ItemsSource = btCandidates;
            SyncBtCombo.SelectedItem = selectedBt;

            SyncMicCombo.ItemsSource = captureDevices;
            SyncMicCombo.SelectedItem = captureDevices.FirstOrDefault(d => string.Equals(d.Id, savedMicId, StringComparison.OrdinalIgnoreCase))
                                        ?? captureDevices.FirstOrDefault(d => d.IsDefault)
                                        ?? captureDevices.FirstOrDefault();

            UpdateVirtualBusHint(bestBus, virtualBuses.Count > 0);
            UpdateHandsFreeAlert(selectedBt);
            if (!_syncEngine.IsRunning)
            {
                SyncBtBadge.Text = selectedBt?.IsOffline == true ? Loc.Get("BadgeOffline") : Loc.Get("BadgeIdle");
            }

            bool changed = false;
            if (string.IsNullOrWhiteSpace(_syncState.Config.PcDeviceId) && selectedPc is not null)
            {
                _syncState.Config.PcDeviceId = selectedPc.Id;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(_syncState.Config.BtDeviceId) && selectedBt is not null && !selectedBt.IsOffline)
            {
                _syncState.Config.BtDeviceId = selectedBt.Id;
                _syncState.Config.BtDeviceLastKnownName = selectedBt.FriendlyName;
                changed = true;
            }
            if (bestBus is not null && string.IsNullOrWhiteSpace(_syncState.Config.VirtualBusDeviceId))
            {
                _syncState.Config.VirtualBusDeviceId = bestBus.Id;
                changed = true;
            }
            if (changed)
            {
                _syncState.Save();
            }
        }
        finally
        {
            _suppressSyncUiEvents = prev;
        }
    }

    public bool ToggleSyncFromExternal(out string feedbackMessage)
    {
        if (_syncEngine.IsRunning)
        {
            StopSyncAndUpdateUi();
            feedbackMessage = Loc.Get("SyncBalloonStopped");
            return true;
        }

        RefreshSyncDevices();

        bool started = StartSyncFromUi(out string? err);
        feedbackMessage = started
            ? Loc.Get("SyncBalloonStarted")
            : (err ?? Loc.Get("SyncStartFail"));
        return started;
    }

    private void SyncStartStopBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_syncEngine.IsRunning)
        {
            StopSyncAndUpdateUi();
        }
        else
        {
            StartSyncFromUi(out _);
        }
    }

    private bool StartSyncFromUi(out string? error)
    {
        FlushPendingSyncProfileSave();

        var pc = SyncPcCombo.SelectedItem as AudioDeviceInfo;
        var bt = SyncBtCombo.SelectedItem as AudioDeviceInfo;
        var bus = SyncBusCombo.SelectedItem as AudioDeviceInfo;
        bool directMirror = SyncDirectMirrorCheck.IsChecked ?? false;

        if (bt is null || bt.IsOffline)
        {
            string offlineName = bt?.FriendlyName ?? "Bluetooth";
            error = Loc.Format("BtOfflineErrFmt", offlineName);
            ShowSyncAlert(error);
            return false;
        }

        var opts = new EngineStartOptions
        {
            PcDeviceId = pc?.Id ?? _syncState.Config.PcDeviceId ?? string.Empty,
            BtDeviceId = bt.Id,
            VirtualBusDeviceId = bus?.Id ?? _syncState.Config.VirtualBusDeviceId,
            DirectMirrorMode = directMirror,
            AutoSwitchDefaultDevice = SyncAutoSwitchCheck.IsChecked ?? true,
            SafetyBufferMs = GetSelectedSafetyBufferMs(),
            DelayOffsetMs = SyncDelaySlider.Value,
            PcVolume = (float)(SyncPcVolSlider.Value / 100.0),
            BtVolume = (float)(SyncBtVolSlider.Value / 100.0),
            PcMuted = SyncPcMuteBtn.IsChecked ?? false,
            BtMuted = SyncBtMuteBtn.IsChecked ?? false
        };

        if (!_syncEngine.TryStart(opts, out error))
        {
            ShowSyncAlert(error ?? Loc.Get("SyncStartFail"));
            return false;
        }

        DismissSyncAlert();
        UpdateSyncRunningUiState(true);
        return true;
    }

    private void StopSyncAndUpdateUi()
    {
        _syncEngine.Stop();
        SyncMetronomeToggle.IsChecked = false;
        UpdateSyncRunningUiState(false);
    }

    private void UpdateSyncRunningUiState(bool running)
    {
        SyncHeaderDot.Visibility = running ? Visibility.Visible : Visibility.Collapsed;

        if (running)
        {
            SyncStartStopText.Text = Loc.Get("SyncStop");
            SyncStartStopBtn.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
        }
        else
        {
            SyncStartStopText.Text = Loc.Get("SyncStart");
            SyncStartStopBtn.Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
            SyncVuInput.Reset();
            SyncVuPc.Reset();
            SyncVuBt.Reset();
            SyncStatusDot.Fill = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
            SyncStatusText.Text = Loc.Get("SyncStopped");
            SyncTelemetryText.Text = Loc.Get("SyncIdleSubtitle");
            SyncPcBadge.Text = Loc.Get("BadgeIdle");
            var bt = SyncBtCombo.SelectedItem as AudioDeviceInfo;
            SyncBtBadge.Text = bt?.IsOffline == true ? Loc.Get("BadgeOffline") : Loc.Get("BadgeIdle");
        }

        SyncPcCombo.IsEnabled = !running;
        SyncBtCombo.IsEnabled = !running;
        SyncBusCombo.IsEnabled = !running;
        SyncDirectMirrorCheck.IsEnabled = !running;
        SyncAutoSwitchCheck.IsEnabled = !running;

        UpdateSyncTelemetryTimerState();
    }

    public void RefreshSyncDynamicTexts()
    {
        UpdateSyncRunningUiState(_syncEngine.IsRunning);
        UpdateSyncDelayLabels(SyncDelaySlider.Value);
        if (_calibrationCts is null)
        {
            SyncCalibrateText.Text = Loc.Get("CalibrateBtn");
        }
        UpdateVirtualBusHint(SyncBusCombo.SelectedItem as AudioDeviceInfo, SyncBusCombo.Items.Count > 0);
        UpdateHandsFreeAlert(SyncBtCombo.SelectedItem as AudioDeviceInfo);
    }

    private void SyncTelemetryTimer_Tick(object? sender, EventArgs e)
    {
        var t = _syncEngine.GetTelemetry();
        if (!t.IsRunning) return;

        SyncVuInput.UpdateLevels(t.InputPeakL, t.InputPeakR);
        SyncVuPc.UpdateLevels(t.DirectMirrorMode ? 0f : t.PcPeakL, t.DirectMirrorMode ? 0f : t.PcPeakR);
        SyncVuBt.UpdateLevels(t.BtPeakL, t.BtPeakR);

        if (!string.IsNullOrWhiteSpace(t.EngineError))
        {
            ShowSyncAlert(t.EngineError);
            StopSyncAndUpdateUi();
            return;
        }

        double offset = SyncDelaySlider.Value;
        double pcDelay = offset >= 0 ? offset : 0;
        double btDelay = offset < 0 ? -offset : 0;

        SyncPcBadge.Text = t.DirectMirrorMode ? "Direct Mirror" : FormatWorkerBadge(t.PcState, pcDelay);
        SyncBtBadge.Text = FormatWorkerBadge(t.BtState, btDelay);

        if (t.BtState == RenderWorkerState.Reconnecting || t.PcState == RenderWorkerState.Reconnecting)
        {
            SyncStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
            SyncStatusText.Text = Loc.Get("SyncReconnecting");
        }
        else if (t.DirectMirrorMode)
        {
            SyncStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
            SyncStatusText.Text = Loc.Get("SyncRunningMirror");
        }
        else
        {
            SyncStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58));
            SyncStatusText.Text = Loc.Get("SyncRunningSynced");
        }

        long underruns = t.PcUnderruns + t.BtUnderruns;
        SyncTelemetryText.Text = Loc.Format(
            "SyncTelemetryFmt",
            $"{t.CaptureSampleRate / 1000.0:0.#}",
            $"{t.PcLatencyMs:0}",
            $"{t.BtLatencyMs:0}",
            underruns);
    }

    private static string FormatWorkerBadge(RenderWorkerState state, double delayMs) => state switch
    {
        RenderWorkerState.Running => delayMs > 0 ? Loc.Format("BadgeActiveDelay", $"{delayMs:0}") : Loc.Get("BadgeActive"),
        RenderWorkerState.Starting => Loc.Get("BadgeStarting"),
        RenderWorkerState.Reconnecting => Loc.Get("BadgeReconnecting"),
        RenderWorkerState.Error => Loc.Get("BadgeError"),
        _ => Loc.Get("BadgeIdle")
    };

    private void SyncDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        double val = Math.Round(e.NewValue);
        UpdateSyncDelayLabels(val);
        if (_suppressSyncUiEvents) return;
        _engineSetDelay(val);
        ScheduleSaveSyncProfile();
    }

    private void _engineSetDelay(double val) => _syncEngine.SetDelayOffsetMs(val);

    private void SyncDelayNudge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && double.TryParse(btn.Tag?.ToString(), out double delta))
        {
            SyncDelaySlider.Value = Math.Clamp(Math.Round(SyncDelaySlider.Value) + delta, -200, 500);
        }
    }

    private void SyncDelayZero_Click(object sender, RoutedEventArgs e)
    {
        SyncDelaySlider.Value = 0;
    }

    private void UpdateSyncDelayLabels(double offsetMs)
    {
        int rounded = (int)Math.Round(offsetMs);
        string unit = Loc.IsEnglish ? "ms" : "мс";
        SyncDelayReadout.Text = rounded >= 0 ? $"+{rounded} {unit}" : $"{rounded} {unit}";

        if (SyncDirectMirrorCheck?.IsChecked == true)
        {
            SyncDelayExplain.Text = Loc.Get("DelayMirror");
            return;
        }

        SyncDelayExplain.Text = rounded switch
        {
            > 0 => Loc.Format("DelayPcWaits", rounded),
            < 0 => Loc.Format("DelayBtWaits", -rounded),
            _ => Loc.Get("DelayZero")
        };
    }

    private void SyncPcVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        int pct = (int)Math.Round(e.NewValue);
        SyncPcVolText.Text = $"{pct}%";
        if (_suppressSyncUiEvents) return;
        _syncEngine.SetPcVolume((float)(e.NewValue / 100.0));
        ScheduleSaveSyncProfile();
    }

    private void SyncBtVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        int pct = (int)Math.Round(e.NewValue);
        SyncBtVolText.Text = $"{pct}%";
        if (_suppressSyncUiEvents) return;
        _syncEngine.SetBtVolume((float)(e.NewValue / 100.0));
        ScheduleSaveSyncProfile();
    }

    private void SyncPcMuteBtn_Click(object sender, RoutedEventArgs e)
    {
        bool muted = SyncPcMuteBtn.IsChecked == true;
        SyncPcMuteIcon.Text = muted ? "🔇" : "🔊";
        _syncEngine.SetPcMuted(muted);
    }

    private void SyncBtMuteBtn_Click(object sender, RoutedEventArgs e)
    {
        bool muted = SyncBtMuteBtn.IsChecked == true;
        SyncBtMuteIcon.Text = muted ? "🔇" : "🔊";
        _syncEngine.SetBtMuted(muted);
    }

    private void SyncPcCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressSyncUiEvents || _syncState is null) return;
        SaveSelectedSyncDeviceIds();
    }

    private void SyncBtCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressSyncUiEvents || _syncState is null) return;
        var bt = SyncBtCombo.SelectedItem as AudioDeviceInfo;
        UpdateHandsFreeAlert(bt);

        if (bt is not null)
        {
            var profile = _syncState.TryGetSpeakerProfile(bt.Id);
            if (profile is not null)
            {
                _suppressSyncUiEvents = true;
                try
                {
                    SyncDelaySlider.Value = Math.Clamp(profile.DelayMs, -200, 500);
                    UpdateSyncDelayLabels(SyncDelaySlider.Value);
                    SyncPcVolSlider.Value = Math.Clamp(profile.PcVolume * 100.0, 0, 150);
                    SyncPcVolText.Text = $"{Math.Round(SyncPcVolSlider.Value)}%";
                    SyncBtVolSlider.Value = Math.Clamp(profile.BtVolume * 100.0, 0, 150);
                    SyncBtVolText.Text = $"{Math.Round(SyncBtVolSlider.Value)}%";
                }
                finally
                {
                    _suppressSyncUiEvents = false;
                }
            }
        }

        SaveSelectedSyncDeviceIds();
    }

    private void SyncMicCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressSyncUiEvents || _syncState is null) return;
        SaveSelectedSyncDeviceIds();
    }

    private void SyncBusCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressSyncUiEvents || _syncState is null) return;
        var bus = SyncBusCombo.SelectedItem as AudioDeviceInfo;
        UpdateVirtualBusHint(bus, SyncBusCombo.Items.Count > 0);
        SaveSelectedSyncDeviceIds();
    }

    private void SaveSelectedSyncDeviceIds()
    {
        var cfg = _syncState.Config;
        if (SyncPcCombo.SelectedItem is AudioDeviceInfo pc)
            cfg.PcDeviceId = pc.Id;
        if (SyncBtCombo.SelectedItem is AudioDeviceInfo bt && !bt.IsOffline)
        {
            cfg.BtDeviceId = bt.Id;
            cfg.BtDeviceLastKnownName = bt.FriendlyName;
        }
        if (SyncBusCombo.SelectedItem is AudioDeviceInfo bus)
            cfg.VirtualBusDeviceId = bus.Id;
        if (SyncMicCombo.SelectedItem is AudioDeviceInfo mic)
            cfg.MicDeviceId = mic.Id;
        _syncState.Save();
    }

    private void ScheduleSaveSyncProfile()
    {
        _hasPendingSyncProfileSave = true;
        _syncProfileDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _syncProfileDebounce.Stop();
        _syncProfileDebounce.Tick -= SyncProfileDebounce_Tick;
        _syncProfileDebounce.Tick += SyncProfileDebounce_Tick;
        _syncProfileDebounce.Start();
    }

    private void SyncProfileDebounce_Tick(object? sender, EventArgs e)
    {
        _syncProfileDebounce?.Stop();
        FlushPendingSyncProfileSave();
    }

    private void FlushPendingSyncProfileSave()
    {
        if (!_hasPendingSyncProfileSave) return;
        _hasPendingSyncProfileSave = false;
        SaveCurrentSyncSpeakerProfile();
    }

    private void SaveCurrentSyncSpeakerProfile()
    {
        _hasPendingSyncProfileSave = false;
        double delay = Math.Round(SyncDelaySlider.Value);
        float pcVol = (float)(SyncPcVolSlider.Value / 100.0);
        float btVol = (float)(SyncBtVolSlider.Value / 100.0);

        _syncState.Config.DelayMs = delay;
        _syncState.Config.PcVolume = pcVol;
        _syncState.Config.BtVolume = btVol;

        if (SyncBtCombo.SelectedItem is AudioDeviceInfo bt && !string.IsNullOrWhiteSpace(bt.Id))
        {
            _syncState.UpsertSpeakerProfile(bt.Id, bt.FriendlyName, delay, pcVol, btVol);
        }
        else
        {
            _syncState.Save();
        }
    }

    private void SyncMetronomeToggle_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = SyncMetronomeToggle.IsChecked == true;
        if (enabled && !_syncEngine.IsRunning && !StartSyncFromUi(out _))
        {
            SyncMetronomeToggle.IsChecked = false;
            return;
        }
        _syncEngine.MetronomeEnabled = enabled;
    }

    private async void SyncCalibrateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_calibrationCts is not null)
        {
            _calibrationCts.Cancel();
            return;
        }

        var pc = SyncPcCombo.SelectedItem as AudioDeviceInfo;
        var bt = SyncBtCombo.SelectedItem as AudioDeviceInfo;
        var mic = SyncMicCombo.SelectedItem as AudioDeviceInfo;

        if (pc is null || bt is null || bt.IsOffline)
        {
            ShowSyncAlert(Loc.Get("CalibNeedSpeakers"));
            return;
        }
        if (string.Equals(pc.Id, bt.Id, StringComparison.OrdinalIgnoreCase))
        {
            ShowSyncAlert(Loc.Get("CalibNeedDifferent"));
            return;
        }
        if (mic is null)
        {
            ShowSyncAlert(Loc.Get("CalibNeedMic"));
            return;
        }

        bool wasRunning = _syncEngine.IsRunning;
        if (wasRunning)
        {
            StopSyncAndUpdateUi();
        }

        _calibrationCts = new CancellationTokenSource();
        SyncCalibrateText.Text = Loc.Get("CalibrateCancel");
        SyncStartStopBtn.IsEnabled = false;
        SyncCalibrationStatus.Visibility = Visibility.Visible;
        SyncCalibrationStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0xC8, 0xFA));
        SyncCalibrationStatus.Text = Loc.Get("CalibStarting");

        try
        {
            var result = await AcousticCalibrator.RunCalibrationAsync(
                pc.Id,
                bt.Id,
                mic.Id,
                msg => Dispatcher.Invoke(() => SyncCalibrationStatus.Text = msg),
                _calibrationCts.Token);

            if (result.Success)
            {
                SyncCalibrationStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58));
                SyncCalibrationStatus.Text = Loc.Format("CalibSuccessFmt", result.Message);
                SyncDelaySlider.Value = result.OffsetMs;
                SaveCurrentSyncSpeakerProfile();
            }
            else
            {
                SyncCalibrationStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
                SyncCalibrationStatus.Text = $"⚠ {result.Message}";
            }
        }
        catch (Exception ex)
        {
            SyncCalibrationStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
            SyncCalibrationStatus.Text = Loc.Format("CalibErrorFmt", ex.Message);
        }
        finally
        {
            _calibrationCts.Dispose();
            _calibrationCts = null;
            SyncCalibrateText.Text = Loc.Get("CalibrateBtn");
            SyncStartStopBtn.IsEnabled = true;

            if (wasRunning)
            {
                StartSyncFromUi(out _);
            }
        }
    }

    private void SyncRefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshSyncDevices();
    }

    private void SyncResetAudioBtn_Click(object sender, RoutedEventArgs e)
    {
        StopSyncAndUpdateUi();
        _syncState.ClearRecoveryFlag();

        string? selectedPcId = (SyncPcCombo.SelectedItem as AudioDeviceInfo)?.Id ?? _syncState.Config.PcDeviceId;
        if (_syncDevices.ForceRestoreToPhysicalSpeakers(selectedPcId, preferRealtekHdaFirst: true, out string? restoredName, out string? err))
        {
            ShowSyncAlert(Loc.Format("ResetSuccessFmt", restoredName ?? string.Empty));
        }
        else
        {
            ShowSyncAlert(err ?? Loc.Get("ResetFailed"));
        }
    }

    private void SyncOptionCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSyncUiEvents) return;
        _syncState.Config.AutoSwitchDefaultDevice = SyncAutoSwitchCheck.IsChecked ?? true;
        _syncState.Save();
    }

    private void SyncDirectMirrorCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSyncUiEvents) return;
        _syncState.Config.DirectMirrorMode = SyncDirectMirrorCheck.IsChecked ?? false;
        _syncState.Save();
        ApplyDirectMirrorUiState();
    }

    private void ApplyDirectMirrorUiState()
    {
        bool mirror = SyncDirectMirrorCheck.IsChecked ?? false;
        SyncDelaySlider.IsEnabled = !mirror;
        SyncPcVolSlider.IsEnabled = !mirror;
        SyncPcMuteBtn.IsEnabled = !mirror;
        UpdateSyncDelayLabels(SyncDelaySlider.Value);
    }

    private void SyncSafetyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressSyncUiEvents || _syncState is null || _syncEngine is null) return;
        double buf = GetSelectedSafetyBufferMs();
        _syncState.Config.SafetyBufferMs = buf;
        _syncState.Save();
        _syncEngine.SetSafetyBufferMs(buf);
    }

    private double GetSelectedSafetyBufferMs()
    {
        if (SyncSafetyCombo.SelectedItem is ComboBoxItem item &&
            double.TryParse(item.Tag?.ToString(), out double val))
        {
            return val;
        }
        return 25.0;
    }

    private void UpdateVirtualBusHint(AudioDeviceInfo? bus, bool hasAnyBus)
    {
        if (!hasAnyBus || bus is null)
        {
            SyncBusStatusText.Text = Loc.Get("BusMissing");
            SyncBusStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));
        }
        else
        {
            SyncBusStatusText.Text = Loc.Format("BusActiveFmt", bus.FriendlyName);
            SyncBusStatusText.Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
        }
    }

    private void UpdateHandsFreeAlert(AudioDeviceInfo? bt)
    {
        if (bt?.Category == AudioDeviceCategory.BluetoothHandsFree)
        {
            ShowSyncAlert(Loc.Format("HandsFreeWarnFmt", bt.FriendlyName));
        }
        else if (SyncAlertBanner.Visibility == Visibility.Visible &&
                 SyncAlertText.Text.Contains("Hands-Free AG", StringComparison.Ordinal))
        {
            DismissSyncAlert();
        }
    }

    private void ShowSyncAlert(string text)
    {
        SyncAlertText.Text = text;
        SyncAlertBanner.Visibility = Visibility.Visible;
    }

    private void DismissSyncAlert() => SyncAlertBanner.Visibility = Visibility.Collapsed;

    private void SyncAlertDismiss_Click(object sender, RoutedEventArgs e) => DismissSyncAlert();
}
