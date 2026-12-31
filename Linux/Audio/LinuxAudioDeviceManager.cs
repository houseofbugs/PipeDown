using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PipeDown.Services;

namespace PipeDown.Audio;

public sealed class AudioDeviceInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? StableHardwareId { get; init; }
    public bool IsDefault { get; init; }
    public bool IsVirtualCable { get; init; }
    public bool IsMonitor { get; init; }
    public int Index { get; init; } = -1;

    public override string ToString()
    {
        string prefix = IsDefault ? "[Default] " : "";
        string suffix = IsVirtualCable ? " [Virtual Mic]" : "";
        return $"{prefix}{Name}{suffix}";
    }
}

public sealed class MicEndpointHealth
{
    public bool IsAvailable { get; init; }
    public string EndpointId { get; init; } = "";
    public string Label { get; init; } = "";
    public bool IsMuted { get; init; }
    public float VolumeScalar { get; init; } = 1.0f;
    public bool IsLowVolume => IsAvailable && !IsMuted && VolumeScalar < 0.45f;
    public bool NeedsFix => IsAvailable && (IsMuted || IsLowVolume);

    public string Summary
    {
        get
        {
            if (!IsAvailable)
                return $"{Label}: not active";
            int pct = (int)MathF.Round(VolumeScalar * 100f);
            if (IsMuted)
                return $"{Label} is MUTED in Linux audio ({pct}%)";
            if (IsLowVolume)
                return $"{Label} input volume is very low ({pct}%)";
            return $"{Label}: Healthy ({pct}%)";
        }
    }
}

public sealed class AudioServerInfo
{
    public bool IsAvailable { get; init; }
    public bool IsPipeWire { get; init; }
    public string ServerName { get; init; } = "Unavailable";
    public string ServerVersion { get; init; } = "";
    public string ServerIdentity => $"{ServerName}|{ServerVersion}";
    public string DefaultSource { get; init; } = "";
    public string DefaultSink { get; init; } = "";
    public string? Error { get; init; }

    public string DisplayLabel =>
        !IsAvailable
            ? $"Audio server unavailable ({Error ?? "pactl failed"})"
            : IsPipeWire
                ? $"PipeWire ({ServerVersion})"
                : $"PulseAudio ({ServerVersion})";
}

public sealed class VirtualMicHandle
{
    public bool Success { get; init; }
    public string OwnerId { get; init; } = "";
    public string ServerIdentity { get; init; } = "";
    public string SinkName { get; init; } = LinuxAudioDeviceManager.VirtualSinkName;
    public string SourceName { get; init; } = LinuxAudioDeviceManager.VirtualMicName;
    public int? NullSinkModuleId { get; init; }
    public int? RemapSourceModuleId { get; init; }
    public Process? FallbackLoopbackProcess { get; init; }
    public string? Error { get; init; }
    public bool UsingMonitorFallback { get; init; }
    public bool VerifiedVisibleInServer { get; init; }
}

internal sealed class ParsedModuleRow
{
    public uint Id { get; init; }
    public string ModuleName { get; init; } = "";
    public string RawArgs { get; init; } = "";
    public Dictionary<string, string> Args { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// PipeWire / PulseAudio device enumeration, ownership-verified virtual microphone lifecycle,
/// deterministic hardware-identity microphone resolution, and Linux mic health auto-fix via locale-locked `pactl`.
/// </summary>
public static class LinuxAudioDeviceManager
{
    public const string VirtualSinkName = "pipedown_virtual_sink";
    public const string VirtualMicName = "pipedown_virtual_mic";
    public const string PipeDownMicName = "PipeDown Microphone";
    public const string PipeDownInternalSinkName = "PipeDown Internal Sink";

    private static readonly Regex PercentRegex = new(@"(\d+)%", RegexOptions.Compiled);

    public static bool IsVirtualDeviceName(string? nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId))
            return false;
        return string.Equals(nameOrId, VirtualMicName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(nameOrId, VirtualSinkName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(nameOrId, $"{VirtualSinkName}.monitor", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(nameOrId, PipeDownMicName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(nameOrId, PipeDownInternalSinkName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(nameOrId, "PipeDown_Microphone", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(nameOrId, "PipeDown_Internal_Sink", StringComparison.OrdinalIgnoreCase);
    }

    public static AudioServerInfo GetAudioServerInfo()
    {
        var res = RunPactl(["info"]);
        if (!res.Success)
        {
            return new AudioServerInfo
            {
                IsAvailable = false,
                Error = string.IsNullOrWhiteSpace(res.StdErr) ? "pactl failed to connect to PipeWire/PulseAudio" : res.StdErr.Trim()
            };
        }

        string serverName = "";
        string serverVer = "";
        string defSink = "";
        string defSource = "";

        foreach (string rawLine in res.StdOut.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("Server Name:", StringComparison.OrdinalIgnoreCase))
                serverName = line["Server Name:".Length..].Trim();
            else if (line.StartsWith("Server Version:", StringComparison.OrdinalIgnoreCase))
                serverVer = line["Server Version:".Length..].Trim();
            else if (line.StartsWith("Default Sink:", StringComparison.OrdinalIgnoreCase))
                defSink = line["Default Sink:".Length..].Trim();
            else if (line.StartsWith("Default Source:", StringComparison.OrdinalIgnoreCase))
                defSource = line["Default Source:".Length..].Trim();
        }

        bool isPipeWire = serverName.Contains("PipeWire", StringComparison.OrdinalIgnoreCase);
        return new AudioServerInfo
        {
            IsAvailable = true,
            IsPipeWire = isPipeWire,
            ServerName = string.IsNullOrWhiteSpace(serverName) ? "PulseAudio" : serverName,
            ServerVersion = serverVer,
            DefaultSink = defSink,
            DefaultSource = defSource
        };
    }

    public static string? GetDefaultSourceName()
    {
        var res = RunPactl(["get-default-source"]);
        if (res.Success && !string.IsNullOrWhiteSpace(res.StdOut))
            return res.StdOut.Trim();

        var info = GetAudioServerInfo();
        return string.IsNullOrWhiteSpace(info.DefaultSource) ? null : info.DefaultSource;
    }

    public static string? GetDefaultSinkName()
    {
        var res = RunPactl(["get-default-sink"]);
        if (res.Success && !string.IsNullOrWhiteSpace(res.StdOut))
            return res.StdOut.Trim();

        var info = GetAudioServerInfo();
        return string.IsNullOrWhiteSpace(info.DefaultSink) ? null : info.DefaultSink;
    }

    public static bool SetDefaultSource(string sourceName)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
            return false;
        var res = RunPactl(["set-default-source", sourceName]);
        if (!res.Success)
            LinuxDiagnosticLogger.Warn($"pactl set-default-source '{sourceName}' failed: {res.StdErr.Trim()}");
        return res.Success;
    }

    public static bool SourceExists(string sourceName, bool includeMonitors = true)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
            return false;
        var sources = GetCaptureDevices(includeMonitors);
        return sources.Any(d => string.Equals(d.Id, sourceName, StringComparison.Ordinal));
    }

    public static bool SinkExists(string sinkName)
    {
        if (string.IsNullOrWhiteSpace(sinkName))
            return false;
        var sinks = GetRenderDevices();
        return sinks.Any(d => string.Equals(d.Id, sinkName, StringComparison.Ordinal));
    }

    public static List<AudioDeviceInfo> GetCaptureDevices(bool includeMonitors = false)
    {
        string defaultSource = GetDefaultSourceName() ?? "";
        var res = RunPactl(["list", "sources"]);
        if (!res.Success)
            return [];

        var parsed = ParsePactlDevices(res.StdOut, isSource: true, defaultSource);
        if (!includeMonitors)
            parsed = parsed.Where(d => !d.IsMonitor || IsVirtualDeviceName(d.Id)).ToList();

        return parsed
            .OrderByDescending(d => d.IsDefault && !d.IsVirtualCable)
            .ThenBy(d => d.IsVirtualCable)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<AudioDeviceInfo> GetRenderDevices()
    {
        string defaultSink = GetDefaultSinkName() ?? "";
        var res = RunPactl(["list", "sinks"]);
        if (!res.Success)
            return [];

        var parsed = ParsePactlDevices(res.StdOut, isSource: false, defaultSink);
        return parsed
            .OrderByDescending(d => d.IsDefault && !d.IsVirtualCable)
            .ThenBy(d => d.IsVirtualCable)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Deterministically resolves the user's saved physical microphone without fuzzy matching or silent fallback:
    /// 1) Exact Pulse/PipeWire source ID match
    /// 2) Unique exact stable hardware identity match (bus_path / serial / vendor:product) when supplied
    /// 3) Unique exact display name match (ONLY if exactly 1 physical source matches; zero substring matching!)
    /// 4) If a saved preference exists and none match unambiguously -> wait cleanly (return null, waitingForPreferredMic=true)
    /// 5) Only on fresh installations with no saved preference -> default physical mic or first physical mic
    /// </summary>
    public static AudioDeviceInfo? ResolveSavedOrInitialMicrophone(
        IReadOnlyList<AudioDeviceInfo> captures,
        string? savedId,
        string? savedName,
        out bool waitingForPreferredMic,
        string? savedHardwareId = null)
    {
        waitingForPreferredMic = false;
        var physical = captures.Where(d => !d.IsVirtualCable && !d.IsMonitor).ToList();

        if (!string.IsNullOrWhiteSpace(savedId))
        {
            var byId = physical.FirstOrDefault(d => string.Equals(d.Id, savedId, StringComparison.Ordinal));
            if (byId != null)
                return byId;
        }

        if (!string.IsNullOrWhiteSpace(savedHardwareId))
        {
            var byHw = physical
                .Where(d => !string.IsNullOrWhiteSpace(d.StableHardwareId) &&
                            string.Equals(d.StableHardwareId, savedHardwareId, StringComparison.Ordinal))
                .Take(2)
                .ToArray();
            if (byHw.Length == 1)
                return byHw[0];
        }

        if (!string.IsNullOrWhiteSpace(savedName))
        {
            var exact = physical
                .Where(d => string.Equals(d.Name, savedName, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToArray();
            if (exact.Length == 1)
                return exact[0];
        }

        bool hasSavedPreference = !string.IsNullOrWhiteSpace(savedId) ||
                                  !string.IsNullOrWhiteSpace(savedName) ||
                                  !string.IsNullOrWhiteSpace(savedHardwareId);
        if (hasSavedPreference)
        {
            waitingForPreferredMic = true;
            return null;
        }

        return physical.FirstOrDefault(d => d.IsDefault) ?? physical.FirstOrDefault();
    }

    public static MicEndpointHealth GetMicEndpointHealth(string? sourceId, string? label)
    {
        string display = string.IsNullOrWhiteSpace(label) ? (sourceId ?? "Microphone") : label;
        if (string.IsNullOrWhiteSpace(sourceId))
            return new MicEndpointHealth { IsAvailable = false, Label = display };

        var muteRes = RunPactl(["get-source-mute", sourceId]);
        var volRes = RunPactl(["get-source-volume", sourceId]);
        if (!muteRes.Success || !volRes.Success)
            return new MicEndpointHealth { IsAvailable = false, EndpointId = sourceId, Label = display };

        bool muted = muteRes.StdOut.Contains("yes", StringComparison.OrdinalIgnoreCase);
        float volScalar = 1.0f;
        var matches = PercentRegex.Matches(volRes.StdOut);
        if (matches.Count > 0)
        {
            float maxPct = 0f;
            foreach (Match m in matches)
            {
                if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct))
                    maxPct = MathF.Max(maxPct, pct);
            }
            volScalar = Math.Clamp(maxPct / 100f, 0f, 1.5f);
        }

        return new MicEndpointHealth
        {
            IsAvailable = true,
            EndpointId = sourceId,
            Label = display,
            IsMuted = muted,
            VolumeScalar = volScalar
        };
    }

    public static bool FixMicEndpointHealth(string sourceId, float targetVolumeScalar = 0.90f)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
            return false;

        bool okMute = RunPactl(["set-source-mute", sourceId, "0"]).Success;
        var health = GetMicEndpointHealth(sourceId, sourceId);
        bool okVol = true;
        if (health.IsAvailable && health.VolumeScalar < 0.45f)
        {
            int pct = (int)Math.Clamp(MathF.Round(targetVolumeScalar * 100f), 60f, 100f);
            okVol = RunPactl(["set-source-volume", sourceId, $"{pct}%"]).Success;
        }

        LinuxDiagnosticLogger.Info($"FixMicEndpointHealth('{sourceId}'): muteOk={okMute}, volOk={okVol}");
        return okMute && okVol;
    }

    /// <summary>
    /// Creates an ownership-tagged user-space virtual microphone ("PipeDown Microphone") on PipeWire or PulseAudio,
    /// verifies both sink and source actually become visible in the audio server, and refuses ambiguous cleanup.
    /// </summary>
    public static VirtualMicHandle EnsureVirtualMicrophone(string? ownerToken = null)
    {
        var server = GetAudioServerInfo();
        if (!server.IsAvailable)
        {
            return new VirtualMicHandle
            {
                Success = false,
                Error = server.Error ?? "PipeWire / PulseAudio server not reachable via pactl"
            };
        }

        string ownerId = string.IsNullOrWhiteSpace(ownerToken) ? Guid.NewGuid().ToString("N")[..12] : ownerToken;

        // Clean up exact PipeDown-named virtual modules left over from an ungraceful prior exit
        CleanupOrphanedPipeDownModules();

        // 1. Create the internal 48 kHz mono null sink that PipeDown writes cleaned audio into
        var sinkRes = RunPactl([
            "load-module", "module-null-sink",
            $"sink_name={VirtualSinkName}",
            "rate=48000",
            "channels=1",
            "channel_map=mono",
            $"sink_properties=\"device.description='PipeDown Internal Sink' pipedown.owner={ownerId}\""
        ]);

        if (!sinkRes.Success || !int.TryParse(sinkRes.StdOut.Trim(), out int sinkModId))
        {
            sinkRes = RunPactl([
                "load-module", "module-null-sink",
                $"sink_name={VirtualSinkName}",
                "rate=48000",
                "channels=1",
                $"sink_properties=\"device.description='PipeDown Internal Sink'\""
            ]);
            if (!sinkRes.Success || !int.TryParse(sinkRes.StdOut.Trim(), out sinkModId))
            {
                sinkRes = RunPactl([
                    "load-module", "module-null-sink",
                    $"sink_name={VirtualSinkName}",
                    "rate=48000",
                    "channels=1",
                    "sink_properties=device.description=PipeDown_Internal_Sink"
                ]);
                if (!sinkRes.Success || !int.TryParse(sinkRes.StdOut.Trim(), out sinkModId))
                {
                    string err = string.IsNullOrWhiteSpace(sinkRes.StdErr) ? "Failed to create module-null-sink" : sinkRes.StdErr.Trim();
                    LinuxDiagnosticLogger.Error($"EnsureVirtualMicrophone failed creating null sink: {err}");
                    return new VirtualMicHandle { Success = false, Error = err };
                }
            }
        }

        // Verify sink visibility
        bool sinkVisible = WaitUntil(() => SinkExists(VirtualSinkName), 1200);
        if (!sinkVisible)
        {
            UnloadModuleIfVerified((uint)sinkModId, "module-null-sink", VirtualSinkName, null);
            return new VirtualMicHandle { Success = false, Error = $"Created module-null-sink #{sinkModId}, but sink '{VirtualSinkName}' never became visible." };
        }

        // 2. Expose the sink monitor as a genuine Audio/Source microphone named "PipeDown Microphone"
        var remapRes = RunPactl([
            "load-module", "module-remap-source",
            $"master={VirtualSinkName}.monitor",
            $"source_name={VirtualMicName}",
            "rate=48000",
            "channels=1",
            "channel_map=mono",
            $"source_properties=\"device.description='PipeDown Microphone' pipedown.owner={ownerId}\""
        ]);

        if (!remapRes.Success || !int.TryParse(remapRes.StdOut.Trim(), out int remapModId))
        {
            remapRes = RunPactl([
                "load-module", "module-remap-source",
                $"master={VirtualSinkName}.monitor",
                $"source_name={VirtualMicName}",
                "rate=48000",
                "channels=1",
                "source_properties=\"device.description='PipeDown Microphone'\""
            ]);
            if (!remapRes.Success || !int.TryParse(remapRes.StdOut.Trim(), out remapModId))
            {
                remapRes = RunPactl([
                    "load-module", "module-remap-source",
                    $"master={VirtualSinkName}.monitor",
                    $"source_name={VirtualMicName}",
                    "rate=48000",
                    "channels=1",
                    "source_properties=device.description=PipeDown_Microphone"
                ]);
                if (!remapRes.Success || !int.TryParse(remapRes.StdOut.Trim(), out remapModId))
                {
                    remapModId = -1;
                }
            }
        }

        if (remapModId >= 0)
        {
            bool sourceVisible = WaitUntil(() => SourceExists(VirtualMicName, includeMonitors: false), 1500);
            if (sourceVisible)
            {
                RunPactl(["set-sink-mute", VirtualSinkName, "0"]);
                RunPactl(["set-sink-volume", VirtualSinkName, "100%"]);
                RunPactl(["set-source-mute", VirtualMicName, "0"]);
                RunPactl(["set-source-volume", VirtualMicName, "100%"]);

                LinuxDiagnosticLogger.Info($"Created verified Linux virtual mic '{VirtualMicName}' (owner={ownerId}, sinkMod={sinkModId}, remapMod={remapModId}, server={server.DisplayLabel}).");
                return new VirtualMicHandle
                {
                    Success = true,
                    OwnerId = ownerId,
                    ServerIdentity = server.ServerIdentity,
                    SinkName = VirtualSinkName,
                    SourceName = VirtualMicName,
                    NullSinkModuleId = sinkModId,
                    RemapSourceModuleId = remapModId,
                    VerifiedVisibleInServer = true
                };
            }

            // Remap module loaded but source node never appeared -> clean up remap module and try fallback
            UnloadModuleIfVerified((uint)remapModId, "module-remap-source", VirtualMicName, $"{VirtualSinkName}.monitor");
        }

        // Fallback 2: pw-loopback on PipeWire with async stdout/stderr draining and verified source visibility
        if (server.IsPipeWire)
        {
            Process? pwProc = null;
            try
            {
                var psi = new ProcessStartInfo("pw-loopback")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("--capture-props");
                psi.ArgumentList.Add($"node.target={VirtualSinkName}");
                psi.ArgumentList.Add("--playback-props");
                psi.ArgumentList.Add($"media.class=Audio/Source node.name={VirtualMicName} node.description=\"PipeDown Microphone\"");
                pwProc = Process.Start(psi);
                if (pwProc != null)
                {
                    // Drain child streams asynchronously to prevent pipe deadlocks
                    _ = pwProc.StandardOutput.ReadToEndAsync().ContinueWith(_ => { }, TaskContinuationOptions.None);
                    _ = pwProc.StandardError.ReadToEndAsync().ContinueWith(_ => { }, TaskContinuationOptions.None);

                    bool appeared = WaitUntil(() => !pwProc.HasExited && SourceExists(VirtualMicName, includeMonitors: false), 1500);
                    if (appeared && !pwProc.HasExited)
                    {
                        RunPactl(["set-sink-mute", VirtualSinkName, "0"]);
                        RunPactl(["set-sink-volume", VirtualSinkName, "100%"]);
                        LinuxDiagnosticLogger.Info($"Created verified PipeWire virtual mic via pw-loopback (owner={ownerId}, sinkMod={sinkModId}, pid={pwProc.Id}).");
                        return new VirtualMicHandle
                        {
                            Success = true,
                            OwnerId = ownerId,
                            ServerIdentity = server.ServerIdentity,
                            SinkName = VirtualSinkName,
                            SourceName = VirtualMicName,
                            NullSinkModuleId = sinkModId,
                            FallbackLoopbackProcess = pwProc,
                            VerifiedVisibleInServer = true
                        };
                    }

                    // Failed to appear or exited prematurely -> terminate helper cleanly!
                    try { if (!pwProc.HasExited) pwProc.Kill(entireProcessTree: true); } catch { }
                    try { pwProc.Dispose(); } catch { }
                    pwProc = null;
                }
            }
            catch (Exception ex)
            {
                LinuxDiagnosticLogger.Warn($"pw-loopback fallback unavailable: {ex.Message}");
                if (pwProc != null)
                {
                    try { if (!pwProc.HasExited) pwProc.Kill(entireProcessTree: true); } catch { }
                    try { pwProc.Dispose(); } catch { }
                }
            }
        }

        // Final fallback: raw monitor source — explicitly flagged as UsingMonitorFallback so UI/status never misrepresents it!
        string monitorName = $"{VirtualSinkName}.monitor";
        bool monVisible = WaitUntil(() => SourceExists(monitorName, includeMonitors: true), 1000);
        RunPactl(["set-sink-mute", VirtualSinkName, "0"]);
        RunPactl(["set-sink-volume", VirtualSinkName, "100%"]);
        LinuxDiagnosticLogger.Warn($"module-remap-source unavailable ({remapRes.StdErr.Trim()}); falling back to monitor source '{monitorName}' (visible={monVisible}).");
        return new VirtualMicHandle
        {
            Success = monVisible,
            OwnerId = ownerId,
            ServerIdentity = server.ServerIdentity,
            SinkName = VirtualSinkName,
            SourceName = monitorName,
            NullSinkModuleId = sinkModId,
            UsingMonitorFallback = true,
            VerifiedVisibleInServer = monVisible,
            Error = monVisible ? null : "Virtual sink monitor source did not appear in audio server."
        };
    }

    public static void DestroyVirtualMicrophone(VirtualMicHandle? handle)
    {
        if (handle == null)
            return;

        try
        {
            if (handle.FallbackLoopbackProcess != null)
            {
                if (!handle.FallbackLoopbackProcess.HasExited)
                    handle.FallbackLoopbackProcess.Kill(entireProcessTree: true);
                handle.FallbackLoopbackProcess.Dispose();
            }
        }
        catch { }

        // Verify current module table before unloading ANY cached module ID (protects against recycled IDs after server restart!)
        var liveModules = ListParsedModules();
        var serverNow = GetAudioServerInfo();
        bool serverMatches = string.IsNullOrWhiteSpace(handle.ServerIdentity) ||
                             !serverNow.IsAvailable ||
                             string.Equals(serverNow.ServerIdentity, handle.ServerIdentity, StringComparison.Ordinal);

        if (serverMatches)
        {
            if (handle.RemapSourceModuleId is >= 0)
            {
                UnloadVerifiedFromSnapshot(
                    liveModules,
                    (uint)handle.RemapSourceModuleId.Value,
                    "module-remap-source",
                    expectedPrimaryArgKey: "source_name",
                    expectedPrimaryArgVal: VirtualMicName,
                    expectedMasterVal: $"{VirtualSinkName}.monitor",
                    expectedOwnerId: handle.OwnerId);
            }

            if (handle.NullSinkModuleId is >= 0)
            {
                UnloadVerifiedFromSnapshot(
                    liveModules,
                    (uint)handle.NullSinkModuleId.Value,
                    "module-null-sink",
                    expectedPrimaryArgKey: "sink_name",
                    expectedPrimaryArgVal: VirtualSinkName,
                    expectedMasterVal: null,
                    expectedOwnerId: handle.OwnerId);
            }
        }
        else
        {
            LinuxDiagnosticLogger.Warn($"Skipping cached module ID unload because audio server changed ('{handle.ServerIdentity}' -> '{serverNow.ServerIdentity}').");
        }

        // Also clean any verified exact PipeDown virtual pair matching this owner (or exact unowned PipeDown node pair)
        CleanupOrphanedPipeDownModules(expectedOwnerId: handle.OwnerId);
    }

    /// <summary>
    /// Removes ONLY exact PipeDown-created virtual mic modules:
    /// - module-remap-source with exact source_name=pipedown_virtual_mic AND master=pipedown_virtual_sink.monitor
    /// - module-null-sink with exact sink_name=pipedown_virtual_sink
    /// Refuses substring matches, unrelated module types (e.g. module-loopback), or modules owned by a different owner token.
    /// </summary>
    public static void CleanupOrphanedPipeDownModules(string? expectedOwnerId = null)
    {
        var modules = ListParsedModules();
        var remapIds = new List<uint>();
        var sinkIds = new List<uint>();

        foreach (var mod in modules)
        {
            if (!OwnerMatchesIfPresent(mod.RawArgs, expectedOwnerId))
                continue;

            if (string.Equals(mod.ModuleName, "module-remap-source", StringComparison.Ordinal) &&
                mod.Args.TryGetValue("source_name", out string? srcName) &&
                string.Equals(srcName, VirtualMicName, StringComparison.Ordinal) &&
                mod.Args.TryGetValue("master", out string? master) &&
                string.Equals(master, $"{VirtualSinkName}.monitor", StringComparison.Ordinal))
            {
                remapIds.Add(mod.Id);
            }
            else if (string.Equals(mod.ModuleName, "module-null-sink", StringComparison.Ordinal) &&
                     mod.Args.TryGetValue("sink_name", out string? sinkName) &&
                     string.Equals(sinkName, VirtualSinkName, StringComparison.Ordinal))
            {
                sinkIds.Add(mod.Id);
            }
        }

        // Strictly unload remap sources BEFORE unloading the null sink they depend on
        foreach (uint id in remapIds)
            RunPactl(["unload-module", id.ToString(CultureInfo.InvariantCulture)]);
        foreach (uint id in sinkIds)
            RunPactl(["unload-module", id.ToString(CultureInfo.InvariantCulture)]);
    }

    private static void UnloadModuleIfVerified(uint moduleId, string expectedModuleName, string expectedNameVal, string? expectedMasterVal)
    {
        string key = expectedModuleName == "module-remap-source" ? "source_name" : "sink_name";
        UnloadVerifiedFromSnapshot(ListParsedModules(), moduleId, expectedModuleName, key, expectedNameVal, expectedMasterVal, expectedOwnerId: null);
    }

    private static void UnloadVerifiedFromSnapshot(
        List<ParsedModuleRow> liveModules,
        uint moduleId,
        string expectedModuleName,
        string expectedPrimaryArgKey,
        string expectedPrimaryArgVal,
        string? expectedMasterVal,
        string? expectedOwnerId)
    {
        var match = liveModules.FirstOrDefault(m => m.Id == moduleId);
        if (match == null)
            return;

        if (!string.Equals(match.ModuleName, expectedModuleName, StringComparison.Ordinal))
            return;

        if (!match.Args.TryGetValue(expectedPrimaryArgKey, out string? actualVal) ||
            !string.Equals(actualVal, expectedPrimaryArgVal, StringComparison.Ordinal))
            return;

        if (expectedMasterVal != null &&
            (!match.Args.TryGetValue("master", out string? actualMaster) ||
             !string.Equals(actualMaster, expectedMasterVal, StringComparison.Ordinal)))
            return;

        if (!OwnerMatchesIfPresent(match.RawArgs, expectedOwnerId))
            return;

        RunPactl(["unload-module", moduleId.ToString(CultureInfo.InvariantCulture)]);
    }

    private static bool OwnerMatchesIfPresent(string rawArgs, string? expectedOwnerId)
    {
        if (string.IsNullOrWhiteSpace(expectedOwnerId))
            return true;

        var m = Regex.Match(rawArgs, @"pipedown\.owner=([A-Za-z0-9_-]+)");
        if (!m.Success)
            return true; // legacy/compact fallback without owner property still verified by exact module type + exact args

        return string.Equals(m.Groups[1].Value, expectedOwnerId, StringComparison.Ordinal);
    }

    internal static List<ParsedModuleRow> ListParsedModules()
    {
        var res = RunPactl(["list", "short", "modules"]);
        if (!res.Success)
            return [];

        return ParseShortModuleRows(res.StdOut);
    }

    internal static List<ParsedModuleRow> ParseShortModuleRows(string pactlShortModulesOutput)
    {
        var rows = new List<ParsedModuleRow>();
        foreach (string line in pactlShortModulesOutput.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string[] cols = line.TrimEnd('\r').Split('\t', 4);
            if (cols.Length < 3 || !uint.TryParse(cols[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint modId))
                continue;

            string modName = cols[1].Trim();
            string rawArgs = cols[2];
            rows.Add(new ParsedModuleRow
            {
                Id = modId,
                ModuleName = modName,
                RawArgs = rawArgs,
                Args = ParseModuleKeyValues(rawArgs)
            });
        }
        return rows;
    }

    internal static Dictionary<string, string> ParseModuleKeyValues(string rawArgs)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(rawArgs))
            return map;

        int i = 0;
        int len = rawArgs.Length;
        var token = new StringBuilder();
        while (i < len)
        {
            while (i < len && char.IsWhiteSpace(rawArgs[i])) i++;
            if (i >= len) break;

            token.Clear();
            char quote = '\0';
            while (i < len)
            {
                char c = rawArgs[i];
                if (quote != '\0')
                {
                    if (c == '\\' && i + 1 < len)
                    {
                        token.Append(rawArgs[i + 1]);
                        i += 2;
                        continue;
                    }
                    if (c == quote)
                    {
                        quote = '\0';
                        i++;
                        continue;
                    }
                    token.Append(c);
                    i++;
                }
                else
                {
                    if (char.IsWhiteSpace(c)) break;
                    if (c is '"' or '\'')
                    {
                        quote = c;
                        i++;
                        continue;
                    }
                    token.Append(c);
                    i++;
                }
            }

            string t = token.ToString();
            int eq = t.IndexOf('=');
            if (eq > 0)
            {
                string k = t[..eq];
                string v = t[(eq + 1)..];
                map[k] = v;
            }
        }
        return map;
    }

    private static bool WaitUntil(Func<bool> predicate, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate())
                return true;
            Thread.Sleep(60);
        }
        return predicate();
    }

    private static List<AudioDeviceInfo> ParsePactlDevices(string pactlOutput, bool isSource, string defaultName)
    {
        var list = new List<AudioDeviceInfo>();
        string headerPrefix = isSource ? "Source #" : "Sink #";

        int currentIdx = -1;
        string? name = null;
        string? desc = null;
        string? monitorOf = null;
        string? busPath = null;
        string? serial = null;
        string? vendorId = null;
        string? productId = null;
        string? alsaLongCard = null;
        bool inBlock = false;

        void Commit()
        {
            if (!inBlock || string.IsNullOrWhiteSpace(name))
                return;

            bool isMonitor = isSource &&
                             (!string.IsNullOrWhiteSpace(monitorOf) && !string.Equals(monitorOf, "n/a", StringComparison.OrdinalIgnoreCase)
                              || name.EndsWith(".monitor", StringComparison.OrdinalIgnoreCase));

            string cleanDesc = string.IsNullOrWhiteSpace(desc) ? name : desc;
            cleanDesc = cleanDesc.Replace("PipeDown_Microphone", PipeDownMicName)
                                 .Replace("PipeDown_Internal_Sink", PipeDownInternalSinkName);

            string? stableHw = !string.IsNullOrWhiteSpace(serial)
                ? $"serial:{serial}"
                : !string.IsNullOrWhiteSpace(busPath)
                    ? $"bus:{busPath}"
                    : (!string.IsNullOrWhiteSpace(vendorId) && !string.IsNullOrWhiteSpace(productId))
                        ? $"usb:{vendorId}:{productId}:{alsaLongCard ?? ""}"
                        : null;

            bool isVirt = IsVirtualDeviceName(name) || IsVirtualDeviceName(cleanDesc);
            list.Add(new AudioDeviceInfo
            {
                Id = name,
                Name = cleanDesc,
                StableHardwareId = stableHw,
                IsDefault = string.Equals(name, defaultName, StringComparison.Ordinal),
                IsVirtualCable = isVirt,
                IsMonitor = isMonitor,
                Index = currentIdx
            });
        }

        static string ExtractQuotedProp(string line, string key)
        {
            int idx = line.IndexOf('=');
            if (idx < 0) return "";
            return line[(idx + 1)..].Trim().Trim('"');
        }

        foreach (string rawLine in pactlOutput.Split('\n'))
        {
            string trimmed = rawLine.Trim();
            if (trimmed.StartsWith(headerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                Commit();
                inBlock = true;
                name = null;
                desc = null;
                monitorOf = null;
                busPath = null;
                serial = null;
                vendorId = null;
                productId = null;
                alsaLongCard = null;
                _ = int.TryParse(trimmed[headerPrefix.Length..].Trim(), out currentIdx);
                continue;
            }

            if (!inBlock)
                continue;

            if (trimmed.StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
                name = trimmed["Name:".Length..].Trim();
            else if (trimmed.StartsWith("Description:", StringComparison.OrdinalIgnoreCase))
                desc = trimmed["Description:".Length..].Trim();
            else if (trimmed.StartsWith("Monitor of Sink:", StringComparison.OrdinalIgnoreCase))
                monitorOf = trimmed["Monitor of Sink:".Length..].Trim();
            else if (trimmed.StartsWith("device.bus_path =", StringComparison.OrdinalIgnoreCase))
                busPath = ExtractQuotedProp(trimmed, "device.bus_path");
            else if (trimmed.StartsWith("device.serial =", StringComparison.OrdinalIgnoreCase))
                serial = ExtractQuotedProp(trimmed, "device.serial");
            else if (trimmed.StartsWith("device.vendor.id =", StringComparison.OrdinalIgnoreCase))
                vendorId = ExtractQuotedProp(trimmed, "device.vendor.id");
            else if (trimmed.StartsWith("device.product.id =", StringComparison.OrdinalIgnoreCase))
                productId = ExtractQuotedProp(trimmed, "device.product.id");
            else if (trimmed.StartsWith("alsa.long_card_name =", StringComparison.OrdinalIgnoreCase))
                alsaLongCard = ExtractQuotedProp(trimmed, "alsa.long_card_name");
        }

        Commit();
        return list;
    }

    internal static (bool Success, string StdOut, string StdErr, int ExitCode) RunPactl(string[] args, int timeoutMs = 3500)
    {
        try
        {
            var psi = new ProcessStartInfo("pactl")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.Environment["LC_ALL"] = "C";
            psi.Environment["LANG"] = "C";
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc == null)
                return (false, "", "Failed to start pactl", -1);

            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, "", "pactl timed out", -2);
            }

            string stdOut = outTask.GetAwaiter().GetResult();
            string stdErr = errTask.GetAwaiter().GetResult();
            return (proc.ExitCode == 0, stdOut, stdErr, proc.ExitCode);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message, -3);
        }
    }
}
