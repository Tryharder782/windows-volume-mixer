using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace VolumeMixer.Sync;

public enum AudioDeviceCategory
{
    VirtualBus,
    BluetoothStereo,
    BluetoothHandsFree,
    PhysicalSpeaker,
    Microphone
}

public sealed class AudioDeviceInfo
{
    public required string Id { get; init; }
    public required string FriendlyName { get; init; }
    public string DeviceDesc { get; init; } = string.Empty;
    public string InterfaceName { get; init; } = string.Empty;
    public string EnumeratorName { get; init; } = string.Empty;
    public bool IsDefault { get; init; }
    public bool IsOffline { get; init; }
    public AudioDeviceCategory Category { get; init; }
    public int VirtualBusPriority { get; init; }

    public string DisplayLabel => IsOffline
        ? $"[Отключено] {FriendlyName}"
        : Category switch
        {
            AudioDeviceCategory.VirtualBus => $"[Виртуальная шина] {FriendlyName}",
            AudioDeviceCategory.BluetoothStereo => $"[BT Stereo] {FriendlyName}",
            AudioDeviceCategory.BluetoothHandsFree => $"[Hands-Free ⚠ низкое качество] {FriendlyName}",
            _ => IsDefault ? $"[По умолчанию] {FriendlyName}" : FriendlyName
        };

    public override string ToString() => DisplayLabel;
}

public readonly record struct EndpointVolumeState(float Scalar, bool Muted);

public sealed class SyncDeviceManager : IDisposable
{
    private readonly IMMDeviceEnumerator _enumerator;
    private readonly NotificationSink _sink;
    private bool _disposed;

    public event Action? DevicesChanged;
    public event Action<int, int, string?>? DefaultDeviceChanged;

    public SyncDeviceManager()
    {
        _enumerator = WasapiHelper.CreateEnumerator();
        _sink = new NotificationSink(this);
        _ = _enumerator.RegisterEndpointNotificationCallback(_sink);
    }

    public IReadOnlyList<AudioDeviceInfo> GetRenderDevices()
    {
        string? defaultConsoleId = GetDefaultRenderDeviceId(0);
        return EnumerateEndpoints(EDataFlow.eRender, defaultConsoleId)
            .OrderBy(d => d.Category switch
            {
                AudioDeviceCategory.PhysicalSpeaker => 0,
                AudioDeviceCategory.BluetoothStereo => 1,
                AudioDeviceCategory.VirtualBus => 2,
                AudioDeviceCategory.BluetoothHandsFree => 3,
                _ => 4
            })
            .ThenByDescending(d => d.VirtualBusPriority)
            .ThenBy(d => d.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<AudioDeviceInfo> GetCaptureDevices()
    {
        string? defaultMicId = GetDefaultDeviceIdInternal(EDataFlow.eCapture, ERole.eConsole);
        return EnumerateEndpoints(EDataFlow.eCapture, defaultMicId)
            .OrderByDescending(d => d.IsDefault)
            .ThenBy(d => d.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public AudioDeviceInfo? FindBestVirtualBus(IEnumerable<AudioDeviceInfo> renderDevices)
    {
        return renderDevices
            .Where(d => d.Category == AudioDeviceCategory.VirtualBus)
            .OrderByDescending(d => d.VirtualBusPriority)
            .ThenBy(d => d.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
            .FirstOrDefault();
    }

    public static AudioDeviceInfo? FindDefaultRestoreSpeaker(
        IEnumerable<AudioDeviceInfo> renderDevices,
        string? preferredPhysicalId = null)
    {
        var list = renderDevices.ToList();

        if (!string.IsNullOrWhiteSpace(preferredPhysicalId))
        {
            var preferred = list.FirstOrDefault(d =>
                string.Equals(d.Id, preferredPhysicalId, StringComparison.OrdinalIgnoreCase) &&
                d.Category is not AudioDeviceCategory.VirtualBus and not AudioDeviceCategory.BluetoothHandsFree);
            if (preferred is not null) return preferred;
        }

        return FindRealtekOrDefaultSpeaker(list, preferredPhysicalId);
    }

    public static AudioDeviceInfo? FindRealtekOrDefaultSpeaker(
        IEnumerable<AudioDeviceInfo> renderDevices,
        string? fallbackPhysicalId = null)
    {
        var list = renderDevices.ToList();
        var nonVirtualPhysical = list
            .Where(d => d.Category == AudioDeviceCategory.PhysicalSpeaker)
            .ToList();

        static bool IsNvidia(AudioDeviceInfo d) =>
            d.FriendlyName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            d.InterfaceName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);

        // 1. Realtek High Definition Audio
        var realtek = nonVirtualPhysical.FirstOrDefault(d =>
            !IsNvidia(d) &&
            (d.FriendlyName.Contains("Realtek", StringComparison.OrdinalIgnoreCase) ||
             d.InterfaceName.Contains("Realtek", StringComparison.OrdinalIgnoreCase)));
        if (realtek is not null) return realtek;

        // 2. Generic Microsoft High Definition Audio Device (motherboard analog/line out, excluding NVIDIA GPU HDMI)
        var hdaGeneric = nonVirtualPhysical.FirstOrDefault(d =>
            !IsNvidia(d) &&
            (d.FriendlyName.Contains("High Definition Audio Device", StringComparison.OrdinalIgnoreCase) ||
             d.InterfaceName.Contains("High Definition Audio Device", StringComparison.OrdinalIgnoreCase)));
        if (hdaGeneric is not null) return hdaGeneric;

        // 3. Explicit fallback physical device (e.g. user's selected PC speakers)
        if (!string.IsNullOrWhiteSpace(fallbackPhysicalId))
        {
            var fallback = list.FirstOrDefault(d =>
                string.Equals(d.Id, fallbackPhysicalId, StringComparison.OrdinalIgnoreCase) &&
                d.Category is not AudioDeviceCategory.VirtualBus and not AudioDeviceCategory.BluetoothHandsFree);
            if (fallback is not null) return fallback;
        }

        // 4. Any non-NVIDIA HDAUDIO endpoint
        var hdAudio = nonVirtualPhysical.FirstOrDefault(d =>
            !IsNvidia(d) &&
            d.EnumeratorName.Equals("HDAUDIO", StringComparison.OrdinalIgnoreCase));
        if (hdAudio is not null) return hdAudio;

        // 5. Any remaining physical speaker (preferring non-NVIDIA)
        return nonVirtualPhysical.FirstOrDefault(d => !IsNvidia(d))
               ?? nonVirtualPhysical.FirstOrDefault();
    }

    public string? GetDefaultRenderDeviceId(int role = 0)
    {
        return GetDefaultDeviceIdInternal(EDataFlow.eRender, (ERole)role);
    }

    public AudioDeviceInfo? GetDeviceById(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        IMMDevice? dev = null;
        try
        {
            int hr = _enumerator.GetDevice(deviceId, out dev);
            if (hr != WasapiConstants.S_OK || dev is null) return null;
            string? defaultId = GetDefaultRenderDeviceId(0);
            return ReadDeviceInfo(dev, EDataFlow.eRender, defaultId);
        }
        catch
        {
            return null;
        }
        finally
        {
            WasapiHelper.SafeReleaseCom(dev);
        }
    }

    public bool SetDefaultRenderDevice(string deviceId, bool includeCommunications, out int hresult)
    {
        hresult = 0;
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            hresult = unchecked((int)0x80070057);
            return false;
        }

        object? policyObj = null;
        try
        {
            policyObj = WasapiHelper.CreatePolicyConfig();
            if (policyObj is IPolicyConfig policy)
            {
                int hr1 = policy.SetDefaultEndpoint(deviceId, ERole.eConsole);
                int hr2 = policy.SetDefaultEndpoint(deviceId, ERole.eMultimedia);
                int hr3 = includeCommunications ? policy.SetDefaultEndpoint(deviceId, ERole.eCommunications) : 0;
                hresult = hr1 != 0 ? hr1 : (hr2 != 0 ? hr2 : hr3);
                if (hresult == 0)
                {
                    return true;
                }
            }

            if (policyObj is IPolicyConfigVista vista)
            {
                int hr1 = vista.SetDefaultEndpoint(deviceId, ERole.eConsole);
                int hr2 = vista.SetDefaultEndpoint(deviceId, ERole.eMultimedia);
                int hr3 = includeCommunications ? vista.SetDefaultEndpoint(deviceId, ERole.eCommunications) : 0;
                hresult = hr1 != 0 ? hr1 : (hr2 != 0 ? hr2 : hr3);
                return hresult == 0;
            }

            hresult = unchecked((int)0x80004002); // E_NOINTERFACE
            return false;
        }
        catch (Exception ex)
        {
            hresult = ex.HResult;
            return false;
        }
        finally
        {
            WasapiHelper.SafeReleaseCom(policyObj);
        }
    }

    public EndpointVolumeState? GetEndpointVolume(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        IMMDevice? dev = null;
        object? volObj = null;
        try
        {
            if (_enumerator.GetDevice(deviceId, out dev) != 0 || dev is null) return null;
            Guid iid = WasapiConstants.IID_IAudioEndpointVolume;
            if (dev.Activate(ref iid, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out volObj) != 0 || volObj is not IAudioEndpointVolume vol)
                return null;

            vol.GetMasterVolumeLevelScalar(out float scalar);
            vol.GetMute(out bool muted);
            return new EndpointVolumeState(scalar, muted);
        }
        catch
        {
            return null;
        }
        finally
        {
            WasapiHelper.SafeReleaseCom(volObj);
            WasapiHelper.SafeReleaseCom(dev);
        }
    }

    public bool SetEndpointVolume(string deviceId, float scalar, bool muted)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        IMMDevice? dev = null;
        object? volObj = null;
        try
        {
            if (_enumerator.GetDevice(deviceId, out dev) != 0 || dev is null) return false;
            Guid iid = WasapiConstants.IID_IAudioEndpointVolume;
            if (dev.Activate(ref iid, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out volObj) != 0 || volObj is not IAudioEndpointVolume vol)
                return false;

            Guid ctx = Guid.Empty;
            vol.SetMute(muted, ref ctx);
            vol.SetMasterVolumeLevelScalar(Math.Clamp(scalar, 0f, 1f), ref ctx);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            WasapiHelper.SafeReleaseCom(volObj);
            WasapiHelper.SafeReleaseCom(dev);
        }
    }

    public bool RestoreAudioRouting(
        RecoveryState recovery,
        string? preferredFallbackDeviceId,
        out string? restoredDeviceName,
        out string? errorMessage)
    {
        restoredDeviceName = null;
        errorMessage = null;
        if (!recovery.WasSwitched) return true;

        bool ok = true;
        if (!string.IsNullOrWhiteSpace(recovery.VirtualBusId))
        {
            SetEndpointVolume(recovery.VirtualBusId, recovery.VirtualBusVolume, recovery.VirtualBusMuted);
        }

        var renderDevices = GetRenderDevices();
        var originalConsole = string.IsNullOrWhiteSpace(recovery.OriginalConsoleId)
            ? null
            : renderDevices.FirstOrDefault(d =>
                string.Equals(d.Id, recovery.OriginalConsoleId, StringComparison.OrdinalIgnoreCase) &&
                d.Category is not AudioDeviceCategory.VirtualBus and not AudioDeviceCategory.BluetoothHandsFree);

        var targetConsole = originalConsole ?? FindDefaultRestoreSpeaker(renderDevices, preferredFallbackDeviceId);
        if (targetConsole is not null)
        {
            if (!SetDefaultRenderDevice(targetConsole.Id, includeCommunications: false, out int hr))
            {
                ok = false;
                errorMessage = $"Не удалось восстановить устройство воспроизведения (HRESULT 0x{hr:X8}).";
            }
            else
            {
                restoredDeviceName = targetConsole.FriendlyName;
                var vol = GetEndpointVolume(targetConsole.Id);
                if (vol.HasValue && vol.Value.Muted)
                {
                    SetEndpointVolume(targetConsole.Id, vol.Value.Scalar, muted: false);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(recovery.OriginalMultimediaId) &&
            !string.Equals(recovery.OriginalMultimediaId, targetConsole?.Id, StringComparison.OrdinalIgnoreCase))
        {
            var mmDevice = renderDevices.FirstOrDefault(d =>
                string.Equals(d.Id, recovery.OriginalMultimediaId, StringComparison.OrdinalIgnoreCase) &&
                d.Category is not AudioDeviceCategory.VirtualBus and not AudioDeviceCategory.BluetoothHandsFree);
            if (mmDevice is not null)
            {
                object? policyObj = null;
                try
                {
                    policyObj = WasapiHelper.CreatePolicyConfig();
                    if (policyObj is IPolicyConfig policy)
                    {
                        _ = policy.SetDefaultEndpoint(mmDevice.Id, ERole.eMultimedia);
                    }
                }
                catch
                {
                    // Best effort for separate multimedia endpoint.
                }
                finally
                {
                    WasapiHelper.SafeReleaseCom(policyObj);
                }
            }
        }

        return ok;
    }

    public bool ForceRestoreToPhysicalSpeakers(
        string? fallbackPhysicalId,
        bool preferRealtekHdaFirst,
        out string? restoredDeviceName,
        out string? errorMessage)
    {
        restoredDeviceName = null;
        errorMessage = null;

        var renderDevices = GetRenderDevices();
        var target = preferRealtekHdaFirst
            ? FindRealtekOrDefaultSpeaker(renderDevices, fallbackPhysicalId)
            : FindDefaultRestoreSpeaker(renderDevices, fallbackPhysicalId);

        if (target is null)
        {
            errorMessage = "Не найдено физическое аудиоустройство для восстановления.";
            return false;
        }

        if (!SetDefaultRenderDevice(target.Id, includeCommunications: true, out int hr))
        {
            errorMessage = $"Не удалось переключить звук на «{target.FriendlyName}» (HRESULT 0x{hr:X8}).";
            return false;
        }

        var vol = GetEndpointVolume(target.Id);
        if (vol.HasValue && vol.Value.Muted)
        {
            SetEndpointVolume(target.Id, vol.Value.Scalar, muted: false);
        }

        restoredDeviceName = target.FriendlyName;
        return true;
    }

    public bool EnsureDefaultIsNotVirtual(string? preferredFallbackDeviceId, out string? restoredDeviceName)
    {
        restoredDeviceName = null;
        string? currentDefaultId = GetDefaultRenderDeviceId(0);
        if (string.IsNullOrWhiteSpace(currentDefaultId)) return false;

        var current = GetDeviceById(currentDefaultId);
        if (current is null || current.Category == AudioDeviceCategory.VirtualBus)
        {
            return ForceRestoreToPhysicalSpeakers(
                preferredFallbackDeviceId,
                preferRealtekHdaFirst: true,
                out restoredDeviceName,
                out _);
        }

        return false;
    }

    private string? GetDefaultDeviceIdInternal(EDataFlow flow, ERole role)
    {
        IMMDevice? dev = null;
        try
        {
            int hr = _enumerator.GetDefaultAudioEndpoint(flow, role, out dev);
            if (hr != WasapiConstants.S_OK || dev is null) return null;
            dev.GetId(out string id);
            return id;
        }
        catch
        {
            return null;
        }
        finally
        {
            WasapiHelper.SafeReleaseCom(dev);
        }
    }

    private List<AudioDeviceInfo> EnumerateEndpoints(EDataFlow flow, string? defaultId)
    {
        var result = new List<AudioDeviceInfo>();
        IMMDeviceCollection? collection = null;
        try
        {
            int hr = _enumerator.EnumAudioEndpoints(flow, WasapiConstants.DEVICE_STATE_ACTIVE, out collection);
            if (hr != WasapiConstants.S_OK || collection is null) return result;

            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                try
                {
                    collection.Item(i, out dev);
                    var info = ReadDeviceInfo(dev, flow, defaultId);
                    if (info is not null)
                    {
                        result.Add(info);
                    }
                }
                catch
                {
                    // Skip broken endpoint.
                }
                finally
                {
                    WasapiHelper.SafeReleaseCom(dev);
                }
            }
        }
        finally
        {
            WasapiHelper.SafeReleaseCom(collection);
        }

        return result;
    }

    private static AudioDeviceInfo? ReadDeviceInfo(IMMDevice dev, EDataFlow flow, string? defaultId)
    {
        dev.GetId(out string id);
        IPropertyStore? store = null;
        string friendlyName = id;
        string deviceDesc = string.Empty;
        string interfaceName = string.Empty;
        string enumeratorName = string.Empty;

        try
        {
            dev.OpenPropertyStore(WasapiConstants.STGM_READ, out store);
            friendlyName = WasapiHelper.ReadStringProperty(store, WasapiConstants.PKEY_Device_FriendlyName)
                           ?? WasapiHelper.ReadStringProperty(store, WasapiConstants.PKEY_Device_DeviceDesc)
                           ?? id;
            deviceDesc = WasapiHelper.ReadStringProperty(store, WasapiConstants.PKEY_Device_DeviceDesc) ?? string.Empty;
            interfaceName = WasapiHelper.ReadStringProperty(store, WasapiConstants.PKEY_DeviceInterface_FriendlyName) ?? string.Empty;
            enumeratorName = WasapiHelper.ReadStringProperty(store, WasapiConstants.PKEY_Device_EnumeratorName) ?? string.Empty;
        }
        catch
        {
            // Keep fallback strings.
        }
        finally
        {
            WasapiHelper.SafeReleaseCom(store);
        }

        var (category, priority) = ClassifyEndpoint(flow, friendlyName, deviceDesc, interfaceName, enumeratorName);
        return new AudioDeviceInfo
        {
            Id = id,
            FriendlyName = friendlyName,
            DeviceDesc = deviceDesc,
            InterfaceName = interfaceName,
            EnumeratorName = enumeratorName,
            IsDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
            Category = category,
            VirtualBusPriority = priority
        };
    }

    internal static (AudioDeviceCategory Category, int VirtualPriority) ClassifyEndpoint(
        EDataFlow flow,
        string friendlyName,
        string deviceDesc,
        string interfaceName,
        string enumeratorName)
    {
        if (flow == EDataFlow.eCapture)
        {
            return (AudioDeviceCategory.Microphone, 0);
        }

        string combined = $"{friendlyName} {deviceDesc} {interfaceName}";

        int virtualPriority = GetVirtualBusPriority(combined);
        if (virtualPriority > 0)
        {
            return (AudioDeviceCategory.VirtualBus, virtualPriority);
        }

        bool isHandsFree = enumeratorName.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("AG Audio", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Головной телефон", StringComparison.OrdinalIgnoreCase);

        if (isHandsFree)
        {
            return (AudioDeviceCategory.BluetoothHandsFree, 0);
        }

        bool isBluetoothStereo = enumeratorName.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase)
            || enumeratorName.Contains("BTH", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("A2DP", StringComparison.OrdinalIgnoreCase);

        if (isBluetoothStereo)
        {
            return (AudioDeviceCategory.BluetoothStereo, 0);
        }

        return (AudioDeviceCategory.PhysicalSpeaker, 0);
    }

    private static int GetVirtualBusPriority(string combined)
    {
        if (combined.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase))
            return 100;

        if (combined.Contains("Virtual Speakers", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("AudioRelay", StringComparison.OrdinalIgnoreCase))
            return 90;

        if (combined.Contains("Steam Streaming Speakers", StringComparison.OrdinalIgnoreCase))
            return 80;

        if (combined.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase))
            return 70;

        if (combined.Contains("Virtual Audio", StringComparison.OrdinalIgnoreCase))
            return 60;

        if (combined.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase))
            return 10;

        return 0;
    }

    private void RaiseDevicesChanged() => DevicesChanged?.Invoke();

    private void RaiseDefaultChanged(EDataFlow flow, ERole role, string? id) =>
        DefaultDeviceChanged?.Invoke((int)flow, (int)role, id);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _ = _enumerator.UnregisterEndpointNotificationCallback(_sink);
        }
        catch
        {
            // Ignore shutdown races.
        }
        WasapiHelper.SafeReleaseCom(_enumerator);
    }

    private sealed class NotificationSink : IMMNotificationClient
    {
        private readonly SyncDeviceManager _owner;
        public NotificationSink(SyncDeviceManager owner) => _owner = owner;

        public int OnDeviceStateChanged(string pwstrDeviceId, int dwNewState)
        {
            _owner.RaiseDevicesChanged();
            return 0;
        }

        public int OnDeviceAdded(string pwstrDeviceId)
        {
            _owner.RaiseDevicesChanged();
            return 0;
        }

        public int OnDeviceRemoved(string pwstrDeviceId)
        {
            _owner.RaiseDevicesChanged();
            return 0;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
        {
            _owner.RaiseDefaultChanged(flow, role, pwstrDefaultDeviceId);
            return 0;
        }

        public int OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key) => 0;
    }
}
