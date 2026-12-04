using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VolumeMixer.Sync;

public sealed class SpeakerProfile
{
    public string DeviceId { get; set; } = string.Empty;
    public string LastKnownName { get; set; } = string.Empty;
    public double DelayMs { get; set; } = 200;
    public float PcVolume { get; set; } = 1.0f;
    public float BtVolume { get; set; } = 1.0f;
}

public sealed class RecoveryState
{
    public bool WasSwitched { get; set; }
    public string? OriginalConsoleId { get; set; }
    public string? OriginalMultimediaId { get; set; }
    public string? VirtualBusId { get; set; }
    public float VirtualBusVolume { get; set; } = 1.0f;
    public bool VirtualBusMuted { get; set; }
}

public sealed class SyncConfig
{
    public string? PcDeviceId { get; set; }
    public string? BtDeviceId { get; set; }
    public string? BtDeviceLastKnownName { get; set; }
    public string? VirtualBusDeviceId { get; set; }
    public string? MicDeviceId { get; set; }

    public double DelayMs { get; set; } = 200;
    public float PcVolume { get; set; } = 1.0f;
    public float BtVolume { get; set; } = 1.0f;

    public bool AutoSwitchDefaultDevice { get; set; } = true;
    public double SafetyBufferMs { get; set; } = 25;
    public bool DirectMirrorMode { get; set; } = false;

    public Dictionary<string, SpeakerProfile> SpeakerProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public RecoveryState Recovery { get; set; } = new();
}

/// <summary>
/// Persists dual-output Music Everywhere sync configuration, speaker delay profiles, and WASAPI recovery state.
/// </summary>
public sealed class SyncStateService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly string _configPath;
    private readonly object _lock = new();

    public SyncConfig Config { get; private set; } = new();

    public event Action? StateChanged;

    public SyncStateService()
    {
        string localDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VolumeMixer");
        Directory.CreateDirectory(localDir);
        _configPath = Path.Combine(localDir, "sync.json");
        Load();
    }

    public void Load()
    {
        lock (_lock)
        {
            if (File.Exists(_configPath))
            {
                if (TryDeserialize(_configPath, out var loaded))
                {
                    Config = loaded;
                    return;
                }
            }
            else
            {
                string legacyPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "MusicEverywhere",
                    "config.json");

                if (File.Exists(legacyPath) && TryDeserialize(legacyPath, out var migrated))
                {
                    Config = migrated;
                    SaveInternal();
                    return;
                }
            }

            Config = new SyncConfig();
            SaveInternal();
        }
    }

    private static bool TryDeserialize(string path, out SyncConfig config)
    {
        try
        {
            string json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<SyncConfig>(json, JsonOptions);
            if (parsed is not null)
            {
                parsed.SpeakerProfiles ??= new Dictionary<string, SpeakerProfile>(StringComparer.OrdinalIgnoreCase);
                parsed.Recovery ??= new RecoveryState();
                config = parsed;
                return true;
            }
        }
        catch
        {
            // Ignore malformed files and fall back to defaults.
        }

        config = new SyncConfig();
        return false;
    }

    public void Save()
    {
        lock (_lock)
        {
            SaveInternal();
        }
    }

    public void NotifyChanged() => StateChanged?.Invoke();

    public void MarkRoutingSwitched(
        string? originalConsoleId,
        string? originalMultimediaId,
        string? virtualBusId,
        float virtualBusVolume,
        bool virtualBusMuted)
    {
        lock (_lock)
        {
            Config.Recovery = new RecoveryState
            {
                WasSwitched = true,
                OriginalConsoleId = originalConsoleId,
                OriginalMultimediaId = originalMultimediaId,
                VirtualBusId = virtualBusId,
                VirtualBusVolume = virtualBusVolume,
                VirtualBusMuted = virtualBusMuted
            };
            SaveInternal();
        }
    }

    public void ClearRecoveryFlag()
    {
        lock (_lock)
        {
            Config.Recovery.WasSwitched = false;
            SaveInternal();
        }
    }

    public SpeakerProfile? TryGetSpeakerProfile(string? btDeviceId)
    {
        if (string.IsNullOrWhiteSpace(btDeviceId)) return null;
        lock (_lock)
        {
            return Config.SpeakerProfiles.TryGetValue(btDeviceId, out var profile) ? profile : null;
        }
    }

    public void UpsertSpeakerProfile(string btDeviceId, string deviceName, double delayMs, float pcVol, float btVol)
    {
        if (string.IsNullOrWhiteSpace(btDeviceId)) return;

        lock (_lock)
        {
            Config.SpeakerProfiles[btDeviceId] = new SpeakerProfile
            {
                DeviceId = btDeviceId,
                LastKnownName = deviceName,
                DelayMs = delayMs,
                PcVolume = pcVol,
                BtVolume = btVol
            };
            SaveInternal();
        }
    }

    private void SaveInternal()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(Config, JsonOptions);
            File.WriteAllText(_configPath, json);
        }
        catch
        {
            // Ignore transient IO failures.
        }
    }
}
