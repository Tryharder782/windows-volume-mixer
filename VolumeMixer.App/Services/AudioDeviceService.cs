using NAudio.CoreAudioApi;
using VolumeMixer.Models;

namespace VolumeMixer.Services;

public sealed class AudioEndpointOption
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool IsDefault { get; init; }
}

public sealed class AudioDeviceService : IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly object _switchLock = new();

    public event Action? ProfileChanged;

    public AudioDeviceService(SettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    private AudioProfilesSettings Profiles => _settingsService.Current.AudioProfiles;

    public bool HasHeadsetProfile =>
        !string.IsNullOrWhiteSpace(Profiles.HeadsetOutputId)
        || !string.IsNullOrWhiteSpace(Profiles.HeadsetOutputName)
        || !string.IsNullOrWhiteSpace(Profiles.HeadsetMicId)
        || !string.IsNullOrWhiteSpace(Profiles.HeadsetMicName);

    public bool HasSpeakersProfile =>
        !string.IsNullOrWhiteSpace(Profiles.SpeakerOutputId)
        || !string.IsNullOrWhiteSpace(Profiles.SpeakerOutputName)
        || !string.IsNullOrWhiteSpace(Profiles.DesktopMicId)
        || !string.IsNullOrWhiteSpace(Profiles.DesktopMicName);

    public bool HasAnyProfileConfigured => HasHeadsetProfile || HasSpeakersProfile;

    public string ActiveProfile
    {
        get
        {
            string? defaultOut = GetDefaultEndpointId(DataFlow.Render);
            if (!string.IsNullOrWhiteSpace(defaultOut))
            {
                if (string.Equals(defaultOut, Profiles.HeadsetOutputId, StringComparison.OrdinalIgnoreCase))
                    return "headset";
                if (string.Equals(defaultOut, Profiles.SpeakerOutputId, StringComparison.OrdinalIgnoreCase))
                    return "speakers";
            }

            return string.Equals(Profiles.ActiveProfile, "headset", StringComparison.OrdinalIgnoreCase)
                ? "headset"
                : "speakers";
        }
    }

    public void SeedNameHintIfMissing(string? deviceId, string? knownName)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(knownName)) return;

        bool changed = false;
        if (string.IsNullOrWhiteSpace(Profiles.HeadsetOutputName)
            && string.Equals(Profiles.HeadsetOutputId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            Profiles.HeadsetOutputName = knownName;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(Profiles.SpeakerOutputName)
            && string.Equals(Profiles.SpeakerOutputId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            Profiles.SpeakerOutputName = knownName;
            changed = true;
        }

        if (changed)
        {
            ResolveAllSlots(saveIfUpdated: true);
        }
    }

    public void RestoreProfileOnStartup()
    {
        ResolveAllSlots(saveIfUpdated: true);

        string? saved = Profiles.ActiveProfile;
        if (string.IsNullOrWhiteSpace(saved)) return;

        if (string.Equals(saved, "headset", StringComparison.OrdinalIgnoreCase))
        {
            ApplyProfile(Profiles.HeadsetOutputId, Profiles.HeadsetMicId);
        }
        else if (string.Equals(saved, "speakers", StringComparison.OrdinalIgnoreCase))
        {
            ApplyProfile(Profiles.SpeakerOutputId, Profiles.DesktopMicId);
        }
    }

    public List<AudioEndpointOption> GetAllOutputs() => EnumerateActiveEndpoints(DataFlow.Render);
    public List<AudioEndpointOption> GetAllInputs() => EnumerateActiveEndpoints(DataFlow.Capture);

    public (List<AudioEndpointOption> Outputs, List<AudioEndpointOption> Inputs) ResolveAndGetAllEndpoints(bool saveIfUpdated = true)
    {
        lock (_switchLock)
        {
            var outputs = EnumerateActiveEndpoints(DataFlow.Render);
            var inputs = EnumerateActiveEndpoints(DataFlow.Capture);
            ResolveSlotsFromLists(outputs, inputs, saveIfUpdated);
            return (outputs, inputs);
        }
    }

    public void ResolveAllSlots(bool saveIfUpdated = true)
    {
        lock (_switchLock)
        {
            var outputs = EnumerateActiveEndpoints(DataFlow.Render);
            var inputs = EnumerateActiveEndpoints(DataFlow.Capture);
            ResolveSlotsFromLists(outputs, inputs, saveIfUpdated);
        }
    }

    private void ResolveSlotsFromLists(
        List<AudioEndpointOption> outputs,
        List<AudioEndpointOption> inputs,
        bool saveIfUpdated)
    {
        bool dirty = false;

        string? hsOutId = Profiles.HeadsetOutputId;
        string? hsOutName = Profiles.HeadsetOutputName;
        if (ResolveSlot(outputs, ref hsOutId, ref hsOutName)) dirty = true;
        Profiles.HeadsetOutputId = hsOutId;
        Profiles.HeadsetOutputName = hsOutName;

        string? spOutId = Profiles.SpeakerOutputId;
        string? spOutName = Profiles.SpeakerOutputName;
        if (ResolveSlot(outputs, ref spOutId, ref spOutName)) dirty = true;
        Profiles.SpeakerOutputId = spOutId;
        Profiles.SpeakerOutputName = spOutName;

        string? hsMicId = Profiles.HeadsetMicId;
        string? hsMicName = Profiles.HeadsetMicName;
        if (ResolveSlot(inputs, ref hsMicId, ref hsMicName)) dirty = true;
        Profiles.HeadsetMicId = hsMicId;
        Profiles.HeadsetMicName = hsMicName;

        string? dtMicId = Profiles.DesktopMicId;
        string? dtMicName = Profiles.DesktopMicName;
        if (ResolveSlot(inputs, ref dtMicId, ref dtMicName)) dirty = true;
        Profiles.DesktopMicId = dtMicId;
        Profiles.DesktopMicName = dtMicName;

        if (dirty && saveIfUpdated)
        {
            _settingsService.Save();
        }
    }

    private bool ResolveSlot(List<AudioEndpointOption> activeList, ref string? savedId, ref string? savedName)
    {
        bool dirty = false;

        if (!string.IsNullOrWhiteSpace(savedId))
        {
            string targetId = savedId;
            var byId = activeList.FirstOrDefault(d => string.Equals(d.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (byId != null)
            {
                if (!string.Equals(savedName, byId.Name, StringComparison.Ordinal))
                {
                    savedName = byId.Name;
                    dirty = true;
                }
                return dirty;
            }

            if (string.IsNullOrWhiteSpace(savedName))
            {
                string? probed = TryGetKnownEndpointName(savedId);
                if (!string.IsNullOrWhiteSpace(probed))
                {
                    savedName = probed;
                    dirty = true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(savedName))
        {
            var match = FindBestNameMatch(activeList, savedName);
            if (match != null)
            {
                savedId = match.Id;
                savedName = match.Name;
                return true;
            }
        }

        return dirty;
    }

    private static AudioEndpointOption? FindBestNameMatch(List<AudioEndpointOption> activeList, string savedName)
    {
        var exact = activeList.FirstOrDefault(d =>
            string.Equals(d.Name, savedName, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;

        string normalizedSaved = NormalizeEndpointName(savedName);
        if (string.IsNullOrWhiteSpace(normalizedSaved)) return null;

        return activeList.FirstOrDefault(d =>
        {
            string normalizedCandidate = NormalizeEndpointName(d.Name);
            return string.Equals(normalizedCandidate, normalizedSaved, StringComparison.OrdinalIgnoreCase)
                || normalizedCandidate.Contains(normalizedSaved, StringComparison.OrdinalIgnoreCase)
                || normalizedSaved.Contains(normalizedCandidate, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static string NormalizeEndpointName(string name)
    {
        // Strip Windows numeric prefixes like "2- Динамики (...)" so USB port changes match reliably.
        string trimmed = name.Trim();
        int dashIdx = trimmed.IndexOf("- ", StringComparison.Ordinal);
        if (dashIdx > 0 && dashIdx <= 3 && int.TryParse(trimmed[..dashIdx], out _))
        {
            trimmed = trimmed[(dashIdx + 2)..].Trim();
        }
        return trimmed;
    }

    private string? TryGetKnownEndpointName(string deviceId)
    {
        try
        {
            using var device = _enumerator.GetDevice(deviceId);
            return string.IsNullOrWhiteSpace(device.FriendlyName) ? null : device.FriendlyName;
        }
        catch
        {
            return null;
        }
    }

    public List<AudioEndpointOption> GetProfileOutputs()
    {
        var list = new List<AudioEndpointOption>(2);
        string? defaultId = GetDefaultEndpointId(DataFlow.Render);

        if (!string.IsNullOrWhiteSpace(Profiles.HeadsetOutputId))
        {
            list.Add(new AudioEndpointOption
            {
                Id = Profiles.HeadsetOutputId,
                Name = Loc.Get("OptHeadset"),
                IsDefault = string.Equals(Profiles.HeadsetOutputId, defaultId, StringComparison.OrdinalIgnoreCase)
            });
        }

        if (!string.IsNullOrWhiteSpace(Profiles.SpeakerOutputId))
        {
            list.Add(new AudioEndpointOption
            {
                Id = Profiles.SpeakerOutputId,
                Name = Loc.Get("OptSpeakers"),
                IsDefault = string.Equals(Profiles.SpeakerOutputId, defaultId, StringComparison.OrdinalIgnoreCase)
            });
        }

        return list;
    }

    public List<AudioEndpointOption> GetProfileInputs()
    {
        var list = new List<AudioEndpointOption>(2);
        string? defaultId = GetDefaultEndpointId(DataFlow.Capture);

        if (!string.IsNullOrWhiteSpace(Profiles.HeadsetMicId))
        {
            list.Add(new AudioEndpointOption
            {
                Id = Profiles.HeadsetMicId,
                Name = Loc.Get("OptHeadsetMic"),
                IsDefault = string.Equals(Profiles.HeadsetMicId, defaultId, StringComparison.OrdinalIgnoreCase)
            });
        }

        if (!string.IsNullOrWhiteSpace(Profiles.DesktopMicId))
        {
            list.Add(new AudioEndpointOption
            {
                Id = Profiles.DesktopMicId,
                Name = Loc.Get("OptDesktopMic"),
                IsDefault = string.Equals(Profiles.DesktopMicId, defaultId, StringComparison.OrdinalIgnoreCase)
            });
        }

        return list;
    }

    public bool SwitchToHeadset(bool notify = true)
    {
        bool changed;
        lock (_switchLock)
        {
            changed = ApplyProfile(Profiles.HeadsetOutputId, Profiles.HeadsetMicId);
            if (!changed && HasHeadsetProfile)
            {
                ResolveAllSlots(saveIfUpdated: true);
                changed = ApplyProfile(Profiles.HeadsetOutputId, Profiles.HeadsetMicId);
            }

            if (changed)
            {
                Profiles.ActiveProfile = "headset";
                _settingsService.Save();
            }
        }

        if (changed && notify) ProfileChanged?.Invoke();
        return changed;
    }

    public bool SwitchToSpeakers(bool notify = true)
    {
        bool changed;
        lock (_switchLock)
        {
            changed = ApplyProfile(Profiles.SpeakerOutputId, Profiles.DesktopMicId);
            if (!changed && HasSpeakersProfile)
            {
                ResolveAllSlots(saveIfUpdated: true);
                changed = ApplyProfile(Profiles.SpeakerOutputId, Profiles.DesktopMicId);
            }

            if (changed)
            {
                Profiles.ActiveProfile = "speakers";
                _settingsService.Save();
            }
        }

        if (changed && notify) ProfileChanged?.Invoke();
        return changed;
    }

    public bool SetDefaultDevice(string deviceId, bool notify = true)
    {
        bool ok;
        lock (_switchLock)
        {
            ok = TrySetDefault(deviceId);
        }

        if (ok && notify)
        {
            ProfileChanged?.Invoke();
        }
        return ok;
    }

    public bool MatchesHeadsetOutput(string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return false;
        if (string.Equals(endpointId, Profiles.HeadsetOutputId, StringComparison.OrdinalIgnoreCase)) return true;

        string? name = TryGetKnownEndpointName(endpointId);
        return !string.IsNullOrWhiteSpace(name)
            && !string.IsNullOrWhiteSpace(Profiles.HeadsetOutputName)
            && FindBestNameMatch([new AudioEndpointOption { Id = endpointId, Name = name }], Profiles.HeadsetOutputName) != null;
    }

    private bool ApplyProfile(string? outputId, string? micId)
    {
        bool outOk = TrySetDefault(outputId);
        bool micOk = TrySetDefault(micId);
        return outOk || micOk;
    }

    private List<AudioEndpointOption> EnumerateActiveEndpoints(DataFlow flow)
    {
        var list = new List<AudioEndpointOption>();
        string? defaultId = GetDefaultEndpointId(flow);

        try
        {
            var devices = _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
            foreach (var device in devices)
            {
                using (device)
                {
                    list.Add(new AudioEndpointOption
                    {
                        Id = device.ID,
                        Name = string.IsNullOrWhiteSpace(device.FriendlyName) ? device.ID : device.FriendlyName,
                        IsDefault = string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase)
                    });
                }
            }
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // Ignore enumeration errors
        }

        return list;
    }

    private string? GetDefaultEndpointId(DataFlow flow)
    {
        try
        {
            using var device = _enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            return device.ID;
        }
        catch
        {
            return null;
        }
    }

    private bool TrySetDefault(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;

        try
        {
            using var device = _enumerator.GetDevice(deviceId);
            if (device.State != DeviceState.Active) return false;

            return PolicyConfigClient.SetDefaultForAllRoles(deviceId);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _enumerator.Dispose();
    }
}
