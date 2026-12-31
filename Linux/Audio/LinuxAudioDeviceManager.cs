using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using PipeDown.Services;

namespace PipeDown.Audio;

public sealed class AudioDeviceInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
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
    public string SinkName { get; init; } = LinuxAudioDeviceManager.VirtualSinkName;
    public string SourceName { get; init; } = LinuxAudioDeviceManager.VirtualMicName;
    public int? NullSinkModuleId { get; init; }
    public int? RemapSourceModuleId { get; init; }
    public Process? FallbackLoopbackProcess { get; init; }
    public string? Error { get; init; }
    public bool UsingMonitorFallback { get; init; }
}

/// <summary>
/// PipeWire / PulseAudio device enumeration, virtual microphone lifecycle, default source routing,
/// and Linux microphone mute/volume health management via locale-locked `pactl`.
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
        return nameOrId.Contains(VirtualMicName, StringComparison.OrdinalIgnoreCase) ||
               nameOrId.Contains(VirtualSinkName, StringComparison.OrdinalIgnoreCase) ||
               nameOrId.Contains("PipeDown Microphone", StringComparison.OrdinalIgnoreCase) ||
               nameOrId.Contains("PipeDown Internal Sink", StringComparison.OrdinalIgnoreCase) ||
               nameOrId.Contains("PipeDown_Microphone", StringComparison.OrdinalIgnoreCase) ||
               nameOrId.Contains("PipeDown_Internal_Sink", StringComparison.OrdinalIgnoreCase);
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
    /// Resolves the user's saved microphone without accidentally falling back to a webcam mic during
    /// boot/hot-plug while a saved USB/wireless headset is still powering on.
    /// </summary>
    public static AudioDeviceInfo? ResolveSavedOrInitialMicrophone(
        IReadOnlyList<AudioDeviceInfo> captures,
        string? savedId,
        string? savedName,
        out bool waitingForPreferredMic)
    {
        waitingForPreferredMic = false;
        var physical = captures.Where(d => !d.IsVirtualCable && !d.IsMonitor).ToList();

        if (!string.IsNullOrWhiteSpace(savedId))
        {
            var byId = physical.FirstOrDefault(d => string.Equals(d.Id, savedId, StringComparison.OrdinalIgnoreCase));
            if (byId != null)
                return byId;
        }

        if (!string.IsNullOrWhiteSpace(savedName))
        {
            var byExactName = physical.FirstOrDefault(d => string.Equals(d.Name, savedName, StringComparison.OrdinalIgnoreCase));
            if (byExactName != null)
                return byExactName;

            var byPartial = physical.FirstOrDefault(d =>
                d.Name.Contains(savedName, StringComparison.OrdinalIgnoreCase) ||
                savedName.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
            if (byPartial != null)
                return byPartial;
        }

        bool hasSavedPreference = !string.IsNullOrWhiteSpace(savedId) || !string.IsNullOrWhiteSpace(savedName);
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
    /// Creates a user-space virtual microphone ("PipeDown Microphone") on PipeWire or PulseAudio.
    /// Uses module-null-sink + module-remap-source so Electron/Discord/WebRTC/Steam recognize it as
    /// a real Audio/Source microphone rather than hiding it as a .monitor device.
    /// </summary>
    public static VirtualMicHandle EnsureVirtualMicrophone()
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

        // Remove stale PipeDown virtual modules from any prior crashed session so we never duplicate
        CleanupOrphanedPipeDownModules();

        // 1. Create the internal 48 kHz mono null sink that PipeDown writes cleaned audio into
        var sinkRes = RunPactl([
            "load-module", "module-null-sink",
            $"sink_name={VirtualSinkName}",
            "rate=48000",
            "channels=1",
            "channel_map=mono",
            "sink_properties=\"device.description='PipeDown Internal Sink'\""
        ]);

        if (!sinkRes.Success || !int.TryParse(sinkRes.StdOut.Trim(), out int sinkModId))
        {
            // Retry without nested quotes for older pactl parsers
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

        // 2. Expose the sink monitor as a genuine Audio/Source microphone named "PipeDown Microphone"
        var remapRes = RunPactl([
            "load-module", "module-remap-source",
            $"master={VirtualSinkName}.monitor",
            $"source_name={VirtualMicName}",
            "rate=48000",
            "channels=1",
            "channel_map=mono",
            "source_properties=\"device.description='PipeDown Microphone'\""
        ]);

        if (remapRes.Success && int.TryParse(remapRes.StdOut.Trim(), out int remapModId))
        {
            // Ensure neither the internal sink nor virtual mic starts muted
            RunPactl(["set-sink-mute", VirtualSinkName, "0"]);
            RunPactl(["set-sink-volume", VirtualSinkName, "100%"]);
            RunPactl(["set-source-mute", VirtualMicName, "0"]);
            RunPactl(["set-source-volume", VirtualMicName, "100%"]);

            LinuxDiagnosticLogger.Info($"Created Linux virtual mic '{VirtualMicName}' (sinkMod={sinkModId}, remapMod={remapModId}, server={server.DisplayLabel}).");
            return new VirtualMicHandle
            {
                Success = true,
                SinkName = VirtualSinkName,
                SourceName = VirtualMicName,
                NullSinkModuleId = sinkModId,
                RemapSourceModuleId = remapModId
            };
        }

        // Retry remap-source without spaces in description for strict parsers
        var remapRetry = RunPactl([
            "load-module", "module-remap-source",
            $"master={VirtualSinkName}.monitor",
            $"source_name={VirtualMicName}",
            "rate=48000",
            "channels=1",
            "source_properties=device.description=PipeDown_Microphone"
        ]);
        if (remapRetry.Success && int.TryParse(remapRetry.StdOut.Trim(), out int remapModId2))
        {
            RunPactl(["set-sink-mute", VirtualSinkName, "0"]);
            RunPactl(["set-sink-volume", VirtualSinkName, "100%"]);
            RunPactl(["set-source-mute", VirtualMicName, "0"]);
            RunPactl(["set-source-volume", VirtualMicName, "100%"]);

            LinuxDiagnosticLogger.Info($"Created Linux virtual mic '{VirtualMicName}' via compact props (sinkMod={sinkModId}, remapMod={remapModId2}).");
            return new VirtualMicHandle
            {
                Success = true,
                SinkName = VirtualSinkName,
                SourceName = VirtualMicName,
                NullSinkModuleId = sinkModId,
                RemapSourceModuleId = remapModId2
            };
        }

        // Fallback 3: try pw-loopback on PipeWire if module-remap-source is absent
        if (server.IsPipeWire)
        {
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
                var pwProc = Process.Start(psi);
                if (pwProc != null && !pwProc.HasExited)
                {
                    Thread.Sleep(250);
                    if (!pwProc.HasExited)
                    {
                        RunPactl(["set-sink-mute", VirtualSinkName, "0"]);
                        RunPactl(["set-sink-volume", VirtualSinkName, "100%"]);
                        LinuxDiagnosticLogger.Info($"Created PipeWire virtual mic via pw-loopback fallback (sinkMod={sinkModId}, pid={pwProc.Id}).");
                        return new VirtualMicHandle
                        {
                            Success = true,
                            SinkName = VirtualSinkName,
                            SourceName = VirtualMicName,
                            NullSinkModuleId = sinkModId,
                            FallbackLoopbackProcess = pwProc
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                LinuxDiagnosticLogger.Warn($"pw-loopback fallback unavailable: {ex.Message}");
            }
        }

        // Final fallback: expose the null sink monitor directly
        RunPactl(["set-sink-mute", VirtualSinkName, "0"]);
        RunPactl(["set-sink-volume", VirtualSinkName, "100%"]);
        LinuxDiagnosticLogger.Warn($"module-remap-source failed ({remapRes.StdErr.Trim()}); falling back to '{VirtualSinkName}.monitor'.");
        return new VirtualMicHandle
        {
            Success = true,
            SinkName = VirtualSinkName,
            SourceName = $"{VirtualSinkName}.monitor",
            NullSinkModuleId = sinkModId,
            UsingMonitorFallback = true
        };
    }

    public static void DestroyVirtualMicrophone(VirtualMicHandle? handle)
    {
        if (handle != null)
        {
            try
            {
                if (handle.FallbackLoopbackProcess != null && !handle.FallbackLoopbackProcess.HasExited)
                    handle.FallbackLoopbackProcess.Kill(entireProcessTree: true);
            }
            catch { }

            if (handle.RemapSourceModuleId.HasValue)
                RunPactl(["unload-module", handle.RemapSourceModuleId.Value.ToString(CultureInfo.InvariantCulture)]);
            if (handle.NullSinkModuleId.HasValue)
                RunPactl(["unload-module", handle.NullSinkModuleId.Value.ToString(CultureInfo.InvariantCulture)]);
        }

        CleanupOrphanedPipeDownModules();
    }

    public static void CleanupOrphanedPipeDownModules()
    {
        var res = RunPactl(["list", "short", "modules"]);
        if (!res.Success)
            return;

        var remapIds = new List<string>();
        var sinkIds = new List<string>();

        foreach (string line in res.StdOut.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            bool isPipeDown = line.Contains(VirtualMicName, StringComparison.OrdinalIgnoreCase) ||
                              line.Contains(VirtualSinkName, StringComparison.OrdinalIgnoreCase);
            if (!isPipeDown)
                continue;

            string[] cols = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 2)
                continue;

            string modId = cols[0].Trim();
            string modName = cols[1].Trim();
            if (modName.Contains("remap-source", StringComparison.OrdinalIgnoreCase))
                remapIds.Add(modId);
            else
                sinkIds.Add(modId);
        }

        // Unload remap sources BEFORE unloading the null sink they depend on
        foreach (string id in remapIds)
            RunPactl(["unload-module", id]);
        foreach (string id in sinkIds)
            RunPactl(["unload-module", id]);
    }

    private static List<AudioDeviceInfo> ParsePactlDevices(string pactlOutput, bool isSource, string defaultName)
    {
        var list = new List<AudioDeviceInfo>();
        string headerPrefix = isSource ? "Source #" : "Sink #";

        int currentIdx = -1;
        string? name = null;
        string? desc = null;
        string? monitorOf = null;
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

            bool isVirt = IsVirtualDeviceName(name) || IsVirtualDeviceName(cleanDesc);
            list.Add(new AudioDeviceInfo
            {
                Id = name,
                Name = cleanDesc,
                IsDefault = string.Equals(name, defaultName, StringComparison.OrdinalIgnoreCase),
                IsVirtualCable = isVirt,
                IsMonitor = isMonitor,
                Index = currentIdx
            });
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
