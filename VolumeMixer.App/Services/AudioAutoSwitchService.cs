using System.Text.RegularExpressions;
using HidSharp;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using VolumeMixer.Sync;

namespace VolumeMixer.Services;

/// <summary>
/// Automatically switches between Headset and Speakers profiles when a supported wireless headset powers on/off
/// (via HID vendor reports) or when a configured headset endpoint connects/disconnects.
/// </summary>
public sealed class AudioAutoSwitchService : IDisposable
{
    private const int HyperXVendorId = 0x03F0;
    private const int HyperXProductId = 0x0A93;
    private const int DeviceStateActive = 0x00000001;

    private readonly AudioDeviceService _deviceService;
    private readonly SettingsService _settingsService;
    private readonly AudioSyncEngine _syncEngine;
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly EndpointWatcher _endpointWatcher;
    private readonly object _switchLock = new();
    private readonly object _hidRestartLock = new();

    private CancellationTokenSource? _hidCts;
    private List<Task> _hidTasks = [];
    private DateTimeOffset _lastAutoSwitchAt = DateTimeOffset.MinValue;
    private string? _lastAutoTarget;
    private bool _disposed;

    public event Action<string>? AutoSwitched;

    public AudioAutoSwitchService(
        AudioDeviceService deviceService,
        SettingsService settingsService,
        AudioSyncEngine syncEngine)
    {
        _deviceService = deviceService;
        _settingsService = settingsService;
        _syncEngine = syncEngine;

        _endpointWatcher = new EndpointWatcher(this);
        try
        {
            _enumerator.RegisterEndpointNotificationCallback(_endpointWatcher);
        }
        catch
        {
            // Ignore registration failures on restricted hosts.
        }

        DeviceList.Local.Changed += OnHidDeviceListChanged;
        RestartHidMonitors();
    }

    private void OnHidDeviceListChanged(object? sender, DeviceListChangedEventArgs e)
    {
        if (_disposed) return;
        RestartHidMonitors();
    }

    private void RestartHidMonitors()
    {
        lock (_hidRestartLock)
        {
            if (_disposed) return;

            StopHidMonitorsInternal();

            var devices = DeviceList.Local
                .GetHidDevices(HyperXVendorId, HyperXProductId)
                .OrderBy(d => d.DevicePath, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (devices.Length == 0) return;

            _hidCts = new CancellationTokenSource();
            var ct = _hidCts.Token;
            var list = new List<Task>(devices.Length);

            foreach (var dev in devices)
            {
                // Monitor col02 where HyperX sends power on/off status reports (6401 / 6403).
                if (GetCollectionName(dev) == "col02" || GetCollectionName(dev) == "unknown")
                {
                    list.Add(Task.Run(() => MonitorHidDevice(dev, ct), CancellationToken.None));
                }
            }

            _hidTasks = list;
        }
    }

    private void StopHidMonitorsInternal()
    {
        try
        {
            _hidCts?.Cancel();
            if (_hidTasks.Count > 0)
            {
                Task.WaitAll(_hidTasks.ToArray(), TimeSpan.FromMilliseconds(800));
            }
        }
        catch
        {
            // Shutdown is best-effort.
        }
        finally
        {
            _hidTasks = [];
            _hidCts?.Dispose();
            _hidCts = null;
        }
    }

    private void MonitorHidDevice(HidDevice device, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!device.TryOpen(out var stream))
                {
                    ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(4));
                    continue;
                }

                using (stream)
                {
                    stream.ReadTimeout = 1000;
                    var buffer = new byte[Math.Max(1, device.GetMaxInputReportLength())];

                    while (!ct.IsCancellationRequested)
                    {
                        try
                        {
                            int read = stream.Read(buffer);
                            if (read <= 0) continue;

                            string hex = Convert.ToHexString(buffer.AsSpan(0, Math.Min(8, read)));
                            if (hex == "6401")
                            {
                                TryAutoSwitchTo("headset");
                            }
                            else if (hex == "6403")
                            {
                                TryAutoSwitchTo("speakers");
                            }
                        }
                        catch (TimeoutException)
                        {
                            // Normal idle timeout when no report arrived.
                        }
                    }
                }
            }
            catch
            {
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(4));
            }
        }
    }

    private void HandleEndpointStateChanged(string deviceId, int newState)
    {
        if (!_settingsService.Current.AudioProfiles.AutoSwitchOnHeadsetPower) return;
        if (_syncEngine.IsRunning) return;

        // If the configured headset endpoint physically connects/disconnects (e.g., USB or Bluetooth), follow it.
        if (_deviceService.MatchesHeadsetOutput(deviceId))
        {
            if (newState == DeviceStateActive)
            {
                TryAutoSwitchTo("headset");
            }
            else
            {
                TryAutoSwitchTo("speakers");
            }
        }
    }

    private void TryAutoSwitchTo(string targetProfile)
    {
        var profiles = _settingsService.Current.AudioProfiles;
        if (!profiles.AutoSwitchOnHeadsetPower) return;

        // Avoid interfering while Music Everywhere dual-output sync manages Virtual Bus routing.
        if (_syncEngine.IsRunning) return;

        lock (_switchLock)
        {
            var now = DateTimeOffset.UtcNow;
            var cooldown = TimeSpan.FromSeconds(Math.Clamp(profiles.AutoSwitchCooldownSeconds, 1, 30));
            if (string.Equals(_lastAutoTarget, targetProfile, StringComparison.OrdinalIgnoreCase)
                && (now - _lastAutoSwitchAt) < cooldown)
            {
                return;
            }

            bool switched = targetProfile == "headset"
                ? _deviceService.SwitchToHeadset()
                : _deviceService.SwitchToSpeakers();

            if (switched)
            {
                _lastAutoTarget = targetProfile;
                _lastAutoSwitchAt = now;
                AutoSwitched?.Invoke(targetProfile);
            }
        }
    }

    private static string GetCollectionName(HidDevice device)
    {
        try
        {
            string path = device.DevicePath ?? string.Empty;
            var match = Regex.Match(path, @"col(?<n>\d+)", RegexOptions.IgnoreCase);
            return match.Success ? $"col{match.Groups["n"].Value}" : "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DeviceList.Local.Changed -= OnHidDeviceListChanged;
        StopHidMonitorsInternal();

        try
        {
            _enumerator.UnregisterEndpointNotificationCallback(_endpointWatcher);
        }
        catch
        {
            // Ignore teardown errors.
        }
        _enumerator.Dispose();
    }

    private sealed class EndpointWatcher(AudioAutoSwitchService owner) : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
            => owner.HandleEndpointStateChanged(deviceId, (int)newState);

        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
