using System.Runtime.InteropServices;

namespace PipeDown.Audio;

public sealed class AudioDeviceInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool IsDefault { get; init; }
    public bool IsVirtualCable { get; init; }
    public bool IsLikelyWebcamOrPhone { get; init; }

    public override string ToString() => IsDefault ? $"{Name} (Default)" : Name;
}

public readonly record struct MicEndpointHealth(
    bool IsAvailable,
    bool PhysicalMuted,
    float PhysicalVolumeScalar,
    bool VirtualMicMuted,
    float VirtualMicVolumeScalar)
{
    public bool NeedsAttention =>
        IsAvailable && (PhysicalMuted || PhysicalVolumeScalar < 0.45f || VirtualMicMuted || VirtualMicVolumeScalar < 0.50f);
}

public static class AudioDeviceManager
{
    public const string PipeDownMicName = "PipeDown Microphone";
    public const string PipeDownInternalSinkName = "PipeDown Internal Audio (Do Not Select)";

    private static readonly string[] VirtualKeywords =
    [
        "pipedown", "cable", "vb-audio", "voicemeeter", "virtual", "vac ", "line 1", "steam streaming", "sonar"
    ];

    private static readonly string[] SecondaryMicKeywords =
    [
        "droidcam", "iriun", "ivcam", "stereomix", "stereo mix"
    ];

    public static List<AudioDeviceInfo> GetCaptureDevices() => EnumerateDevices(EDataFlow.eCapture);

    public static List<AudioDeviceInfo> GetRenderDevices() => EnumerateDevices(EDataFlow.eRender);

    public static bool IsVirtualDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        string lower = name.ToLowerInvariant();
        return VirtualKeywords.Any(k => lower.Contains(k));
    }

    public static AudioDeviceInfo? SelectBestInputMicrophone(IReadOnlyList<AudioDeviceInfo> captureDevices, string? preferredId)
    {
        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            var exact = captureDevices.FirstOrDefault(d =>
                string.Equals(d.Id, preferredId, StringComparison.OrdinalIgnoreCase) && !d.IsVirtualCable);
            if (exact != null) return exact;
        }

        // Respect the user's actual Windows default physical microphone (no vendor bias)
        var defaultReal = captureDevices.FirstOrDefault(d => d.IsDefault && !d.IsVirtualCable && !d.IsLikelyWebcamOrPhone);
        if (defaultReal != null) return defaultReal;

        var anyReal = captureDevices.FirstOrDefault(d => !d.IsVirtualCable && !d.IsLikelyWebcamOrPhone);
        if (anyReal != null) return anyReal;

        return captureDevices.FirstOrDefault(d => !d.IsVirtualCable);
    }

    /// <summary>
    /// Resolves the user's saved physical microphone without hijacking an unrelated webcam or motherboard mic
    /// when a preferred USB/wireless headset hasn't finished enumerating at Windows boot.
    /// Falls back to the system default physical mic ONLY on first launch (when no mic has ever been saved).
    /// </summary>
    public static AudioDeviceInfo? ResolveSavedOrInitialMicrophone(
        IReadOnlyList<AudioDeviceInfo> captureDevices,
        string? savedId,
        string? savedName,
        out bool waitingForSavedMic)
    {
        bool hasSavedPreference = !string.IsNullOrWhiteSpace(savedId) || !string.IsNullOrWhiteSpace(savedName);
        if (hasSavedPreference)
        {
            if (!string.IsNullOrWhiteSpace(savedId))
            {
                var exact = captureDevices.FirstOrDefault(d =>
                    !d.IsVirtualCable && string.Equals(d.Id, savedId, StringComparison.OrdinalIgnoreCase));
                if (exact != null)
                {
                    waitingForSavedMic = false;
                    return exact;
                }
            }

            if (!string.IsNullOrWhiteSpace(savedName))
            {
                var byName = captureDevices.FirstOrDefault(d =>
                    !d.IsVirtualCable && string.Equals(d.Name, savedName, StringComparison.OrdinalIgnoreCase));
                if (byName != null)
                {
                    waitingForSavedMic = false;
                    return byName;
                }
            }

            waitingForSavedMic = true;
            return null;
        }

        waitingForSavedMic = false;
        return SelectBestInputMicrophone(captureDevices, null);
    }

    public static AudioDeviceInfo? FindVirtualCableCaptureEndpoint(IReadOnlyList<AudioDeviceInfo> captureDevices)
    {
        return captureDevices.FirstOrDefault(d =>
                   d.Name.Contains(PipeDownMicName, StringComparison.OrdinalIgnoreCase))
               ?? captureDevices.FirstOrDefault(d =>
                   d.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase) ||
                   d.Name.Contains("VB-Audio Virtual", StringComparison.OrdinalIgnoreCase))
               ?? captureDevices.FirstOrDefault(d => d.IsVirtualCable);
    }

    public static string? GetWindowsDefaultEndpointId(EDataFlow flow, ERole role)
    {
        Guid clsid = WasapiGuids.CLSID_MMDeviceEnumerator;
        Guid iid = WasapiGuids.IID_IMMDeviceEnumerator;

        int hr = NativeMethods.CoCreateInstance(ref clsid, IntPtr.Zero, NativeMethods.CLSCTX_ALL, ref iid, out object enumObj);
        if (hr != 0 || enumObj is not IMMDeviceEnumerator enumerator)
            return null;

        try
        {
            if (enumerator.GetDefaultAudioEndpoint(flow, role, out IMMDevice dev) == 0 && dev != null)
            {
                try
                {
                    if (dev.GetId(out string id) == 0)
                        return id;
                }
                finally
                {
                    Marshal.ReleaseComObject(dev);
                }
            }
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    public static bool SetWindowsDefaultEndpointForRole(string? deviceId, ERole role)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        try
        {
            Guid clsid = WasapiGuids.CLSID_PolicyConfigClient;
            Guid iid = WasapiGuids.IID_IPolicyConfig;
            int hr = NativeMethods.CoCreateInstance(ref clsid, IntPtr.Zero, NativeMethods.CLSCTX_ALL, ref iid, out object obj);
            if (hr != 0 || obj is not IPolicyConfig policy)
                return false;

            try
            {
                return policy.SetDefaultEndpoint(deviceId, role) == 0;
            }
            finally
            {
                Marshal.ReleaseComObject(policy);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Sets a device as the Windows Default Audio Endpoint across Console, Multimedia, and Communications roles.
    /// </summary>
    public static bool SetWindowsDefaultDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        try
        {
            Guid clsid = WasapiGuids.CLSID_PolicyConfigClient;
            Guid iid = WasapiGuids.IID_IPolicyConfig;
            int hr = NativeMethods.CoCreateInstance(ref clsid, IntPtr.Zero, NativeMethods.CLSCTX_ALL, ref iid, out object obj);
            if (hr != 0 || obj is not IPolicyConfig policy)
                return false;

            try
            {
                int r1 = policy.SetDefaultEndpoint(deviceId, ERole.eConsole);
                int r2 = policy.SetDefaultEndpoint(deviceId, ERole.eMultimedia);
                int r3 = policy.SetDefaultEndpoint(deviceId, ERole.eCommunications);
                return r1 == 0 || r2 == 0 || r3 == 0;
            }
            finally
            {
                Marshal.ReleaseComObject(policy);
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool IsActiveDevicePresent(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        IMMDevice? dev = GetNativeDeviceById(deviceId);
        if (dev == null)
            return false;

        try
        {
            if (dev.GetState(out uint state) == 0)
                return state == NativeMethods.DEVICE_STATE_ACTIVE;
            return false;
        }
        finally
        {
            Marshal.ReleaseComObject(dev);
        }
    }

    public static MicEndpointHealth GetMicEndpointHealth(string? physicalMicId, string? virtualCaptureMicId)
    {
        try
        {
            bool physOk = TryReadEndpointVolume(physicalMicId, out bool physMuted, out float physVol);
            if (!physOk)
                return default;

            bool virtOk = TryReadEndpointVolume(virtualCaptureMicId, out bool virtMuted, out float virtVol);
            return new MicEndpointHealth(
                IsAvailable: true,
                PhysicalMuted: physMuted,
                PhysicalVolumeScalar: physVol,
                VirtualMicMuted: virtOk && virtMuted,
                VirtualMicVolumeScalar: virtOk ? virtVol : 1.0f);
        }
        catch
        {
            return default;
        }
    }

    public static bool RepairMicVolumeAndMute(string? physicalMicId, string? virtualCaptureMicId, float targetPhysicalScalar = 0.92f)
    {
        bool changed = false;
        try
        {
            if (TryReadEndpointVolume(physicalMicId, out bool physMuted, out float physVol))
            {
                if (physMuted)
                    changed |= TryWriteEndpointMute(physicalMicId, false);
                if (physVol < 0.55f)
                    changed |= TryWriteEndpointVolume(physicalMicId, Math.Clamp(targetPhysicalScalar, 0.55f, 1.0f));
            }

            if (!string.IsNullOrWhiteSpace(virtualCaptureMicId) &&
                TryReadEndpointVolume(virtualCaptureMicId, out bool virtMuted, out float virtVol))
            {
                if (virtMuted)
                    changed |= TryWriteEndpointMute(virtualCaptureMicId, false);
                if (virtVol < 0.85f)
                    changed |= TryWriteEndpointVolume(virtualCaptureMicId, 1.0f);
            }
        }
        catch { }

        return changed;
    }

    private static bool TryReadEndpointVolume(string? deviceId, out bool muted, out float scalarVolume)
    {
        muted = false;
        scalarVolume = 1.0f;
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        IMMDevice? dev = GetNativeDeviceById(deviceId);
        if (dev == null)
            return false;

        object? volObj = null;
        try
        {
            Guid iidVol = WasapiGuids.IID_IAudioEndpointVolume;
            if (dev.Activate(ref iidVol, NativeMethods.CLSCTX_ALL, IntPtr.Zero, out volObj) != 0 ||
                volObj is not IAudioEndpointVolume epVol)
            {
                return false;
            }

            if (epVol.GetMute(out bool m) != 0)
                return false;
            if (epVol.GetMasterVolumeLevelScalar(out float v) != 0)
                return false;

            muted = m;
            scalarVolume = Math.Clamp(v, 0f, 1f);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (volObj != null)
            {
                try { Marshal.ReleaseComObject(volObj); } catch { }
            }
            try { Marshal.ReleaseComObject(dev); } catch { }
        }
    }

    private static bool TryWriteEndpointMute(string? deviceId, bool muted)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        IMMDevice? dev = GetNativeDeviceById(deviceId);
        if (dev == null)
            return false;

        object? volObj = null;
        try
        {
            Guid iidVol = WasapiGuids.IID_IAudioEndpointVolume;
            if (dev.Activate(ref iidVol, NativeMethods.CLSCTX_ALL, IntPtr.Zero, out volObj) != 0 ||
                volObj is not IAudioEndpointVolume epVol)
            {
                return false;
            }
            return epVol.SetMute(muted, IntPtr.Zero) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (volObj != null)
            {
                try { Marshal.ReleaseComObject(volObj); } catch { }
            }
            try { Marshal.ReleaseComObject(dev); } catch { }
        }
    }

    private static bool TryWriteEndpointVolume(string? deviceId, float scalarVolume)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        IMMDevice? dev = GetNativeDeviceById(deviceId);
        if (dev == null)
            return false;

        object? volObj = null;
        try
        {
            Guid iidVol = WasapiGuids.IID_IAudioEndpointVolume;
            if (dev.Activate(ref iidVol, NativeMethods.CLSCTX_ALL, IntPtr.Zero, out volObj) != 0 ||
                volObj is not IAudioEndpointVolume epVol)
            {
                return false;
            }
            return epVol.SetMasterVolumeLevelScalar(Math.Clamp(scalarVolume, 0f, 1f), IntPtr.Zero) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (volObj != null)
            {
                try { Marshal.ReleaseComObject(volObj); } catch { }
            }
            try { Marshal.ReleaseComObject(dev); } catch { }
        }
    }

    public static AudioDeviceInfo? SelectBestVirtualCableOutput(IReadOnlyList<AudioDeviceInfo> renderDevices, string? preferredId)
    {
        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            var exact = renderDevices.FirstOrDefault(d =>
                string.Equals(d.Id, preferredId, StringComparison.OrdinalIgnoreCase) &&
                !d.Name.Contains("16ch", StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
        }

        var pipeDownSink = renderDevices.FirstOrDefault(d =>
            d.Name.Contains("PipeDown Internal Audio", StringComparison.OrdinalIgnoreCase));
        if (pipeDownSink != null) return pipeDownSink;

        var vbCableStandard = renderDevices.FirstOrDefault(d =>
            d.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase));
        if (vbCableStandard != null) return vbCableStandard;

        var non16ChVirtual = renderDevices.FirstOrDefault(d =>
            d.IsVirtualCable && !d.Name.Contains("16ch", StringComparison.OrdinalIgnoreCase));
        if (non16ChVirtual != null) return non16ChVirtual;

        return renderDevices.FirstOrDefault(d => d.IsVirtualCable);
    }

    public static AudioDeviceInfo? GetDefaultHeadphones(IReadOnlyList<AudioDeviceInfo> renderDevices)
    {
        return renderDevices.FirstOrDefault(d => d.IsDefault && !d.IsVirtualCable)
               ?? renderDevices.FirstOrDefault(d => !d.IsVirtualCable)
               ?? renderDevices.FirstOrDefault();
    }

    private static List<AudioDeviceInfo> EnumerateDevices(EDataFlow flow)
    {
        var list = new List<AudioDeviceInfo>();
        Guid clsid = WasapiGuids.CLSID_MMDeviceEnumerator;
        Guid iid = WasapiGuids.IID_IMMDeviceEnumerator;

        int hr = NativeMethods.CoCreateInstance(ref clsid, IntPtr.Zero, NativeMethods.CLSCTX_ALL, ref iid, out object enumObj);
        if (hr != 0 || enumObj is not IMMDeviceEnumerator enumerator)
            return list;

        string? defaultId = null;
        if (enumerator.GetDefaultAudioEndpoint(flow, ERole.eCommunications, out IMMDevice defComm) == 0 && defComm != null)
        {
            if (defComm.GetId(out string id) == 0)
                defaultId = id;
            Marshal.ReleaseComObject(defComm);
        }
        else if (enumerator.GetDefaultAudioEndpoint(flow, ERole.eConsole, out IMMDevice defConsole) == 0 && defConsole != null)
        {
            if (defConsole.GetId(out string id) == 0)
                defaultId = id;
            Marshal.ReleaseComObject(defConsole);
        }

        if (enumerator.EnumAudioEndpoints(flow, NativeMethods.DEVICE_STATE_ACTIVE, out IMMDeviceCollection collection) == 0 && collection != null)
        {
            if (collection.GetCount(out uint count) == 0)
            {
                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out IMMDevice dev) == 0 && dev != null)
                    {
                        try
                        {
                            if (dev.GetId(out string id) == 0)
                            {
                                string name = GetFriendlyName(dev) ?? $"Audio Device {i + 1}";
                                string lower = name.ToLowerInvariant();
                                bool isVirtual = VirtualKeywords.Any(k => lower.Contains(k));
                                bool isSecondary = SecondaryMicKeywords.Any(k => lower.Contains(k));

                                list.Add(new AudioDeviceInfo
                                {
                                    Id = id,
                                    Name = name,
                                    IsDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
                                    IsVirtualCable = isVirtual,
                                    IsLikelyWebcamOrPhone = isSecondary
                                });
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(dev);
                        }
                    }
                }
            }
            Marshal.ReleaseComObject(collection);
        }

        Marshal.ReleaseComObject(enumerator);
        return list;
    }

    internal static string? GetFriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(NativeMethods.STGM_READ, out IPropertyStore store) != 0 || store == null)
            return null;

        try
        {
            PropertyKey key = WasapiGuids.PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out PropVariant pv) == 0)
            {
                try
                {
                    return pv.GetString();
                }
                finally
                {
                    NativeMethods.PropVariantClear(ref pv);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
        return null;
    }

    internal static IMMDevice? GetNativeDeviceById(string deviceId)
    {
        Guid clsid = WasapiGuids.CLSID_MMDeviceEnumerator;
        Guid iid = WasapiGuids.IID_IMMDeviceEnumerator;
        int hr = NativeMethods.CoCreateInstance(ref clsid, IntPtr.Zero, NativeMethods.CLSCTX_ALL, ref iid, out object enumObj);
        if (hr != 0 || enumObj is not IMMDeviceEnumerator enumerator)
            return null;

        try
        {
            if (enumerator.GetDevice(deviceId, out IMMDevice dev) == 0)
                return dev;
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    public static bool AreVbCableEndpointsNamedClearly()
    {
        var captures = GetCaptureDevices();
        var renders = GetRenderDevices();
        return captures.Any(d => d.Name.Contains(PipeDownMicName, StringComparison.OrdinalIgnoreCase)) &&
               renders.Any(d => d.Name.Contains("PipeDown Internal Audio", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Renames VB-Audio Virtual Cable endpoints to clear PipeDown names via CoreAudio PKEY_Device_DeviceDesc
    /// (requires Administrator / elevated UAC helper process).
    /// </summary>
    public static (bool CaptureRenamed, bool RenderRenamed, string Summary) RenameVbCableEndpointsToPipeDownNames()
    {
        var captures = GetCaptureDevices();
        var renders = GetRenderDevices();

        var capTarget = captures.FirstOrDefault(d =>
                            d.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase) ||
                            d.Name.Contains("PipeDown Microphone", StringComparison.OrdinalIgnoreCase))
                        ?? captures.FirstOrDefault(d => d.IsVirtualCable && d.Name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase))
                        ?? FindVirtualCableCaptureEndpoint(captures);

        var renTarget = renders.FirstOrDefault(d =>
                            (d.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
                             d.Name.Contains("PipeDown Internal Audio", StringComparison.OrdinalIgnoreCase)) &&
                            !d.Name.Contains("16ch", StringComparison.OrdinalIgnoreCase))
                        ?? SelectBestVirtualCableOutput(renders, null);

        bool capOk = capTarget != null && (
            capTarget.Name.StartsWith(PipeDownMicName, StringComparison.OrdinalIgnoreCase) ||
            TrySetEndpointDescription(capTarget.Id, PipeDownMicName));

        bool renOk = renTarget != null && (
            renTarget.Name.StartsWith("PipeDown Internal Audio", StringComparison.OrdinalIgnoreCase) ||
            TrySetEndpointDescription(renTarget.Id, PipeDownInternalSinkName));

        string summary = (capOk, renOk) switch
        {
            (true, true) => $"Virtual audio devices named '{PipeDownMicName}' and '{PipeDownInternalSinkName}'.",
            (true, false) => $"Capture device named '{PipeDownMicName}'.",
            (false, true) => $"Playback sink named '{PipeDownInternalSinkName}'.",
            _ => "VB-Cable endpoints could not be renamed automatically (may require Administrator elevation)."
        };
        return (capOk, renOk, summary);
    }

    public static bool TrySetEndpointDescription(string deviceId, string newDescription)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(newDescription))
            return false;

        PropertyKey key = WasapiGuids.PKEY_Device_DeviceDesc;
        PropVariant pv = PropVariant.CreateString(newDescription);
        try
        {
            try
            {
                Guid clsid = WasapiGuids.CLSID_PolicyConfigClient;
                Guid iid = WasapiGuids.IID_IPolicyConfig;
                int hr = NativeMethods.CoCreateInstance(ref clsid, IntPtr.Zero, NativeMethods.CLSCTX_ALL, ref iid, out object obj);
                if (hr == 0 && obj is IPolicyConfig policy)
                {
                    try
                    {
                        if (policy.SetPropertyValue(deviceId, 0, ref key, ref pv) == 0)
                            return true;
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(policy);
                    }
                }
            }
            catch { }

            IMMDevice? dev = GetNativeDeviceById(deviceId);
            if (dev != null)
            {
                try
                {
                    if (dev.OpenPropertyStore(NativeMethods.STGM_READWRITE, out IPropertyStore store) == 0 && store != null)
                    {
                        try
                        {
                            if (store.SetValue(ref key, ref pv) == 0 && store.Commit() == 0)
                                return true;
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(store);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(dev);
                }
            }
            return false;
        }
        finally
        {
            NativeMethods.PropVariantClear(ref pv);
        }
    }
}
