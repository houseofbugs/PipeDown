using Avalonia;
using PipeDown.Services;

namespace PipeDown;

internal static class Program
{
    public static bool StartMinimizedToTray { get; private set; }
    public static PipeDownController? SharedController { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        // Immediate non-GUI utility flags
        if (args.Any(a => a is "--help" or "-h"))
        {
            PrintUsage();
            return 0;
        }

        if (args.Any(a => a is "--version" or "-v"))
        {
            Console.WriteLine($"PipeDown Linux {LinuxUpdater.GetDisplayVersion()}");
            return 0;
        }

        if (args.Any(a => string.Equals(a, "--check", StringComparison.OrdinalIgnoreCase)))
        {
            return LinuxSelfCheck.Run();
        }

        // CLI remote-control commands for Wayland / tiling WM / shell bindings
        if (TryMapCliIpcCommand(args, out string? ipcCommand))
        {
            if (LinuxIpcService.TrySendCommand(ipcCommand!, out string resp))
            {
                Console.WriteLine(resp);
                return resp.StartsWith("ERROR:", StringComparison.Ordinal) ? 2 : 0;
            }
            Console.Error.WriteLine("PipeDown is not currently running.");
            return 1;
        }

        bool headless = args.Any(a => string.Equals(a, "--headless", StringComparison.OrdinalIgnoreCase));
        StartMinimizedToTray = args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        LinuxDiagnosticLogger.Info($"PipeDown Linux {LinuxUpdater.GetDisplayVersion()} starting (args=[{string.Join(' ', args)}], headless={headless}, session={LinuxDesktopServices.SessionTypeLabel}, de={LinuxDesktopServices.DesktopEnvironment}).");

        // Enforce single-instance before launching Avalonia
        var controller = new PipeDownController();
        if (!controller.Initialize())
        {
            if (!headless)
            {
                LinuxIpcService.TrySendCommand("SHOW", out _);
            }
            else
            {
                Console.WriteLine("PipeDown is already running.");
            }
            controller.Dispose();
            return 0;
        }

        SharedController = controller;

        if (headless)
        {
            return RunHeadlessDaemon(controller);
        }

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            controller.Dispose();
        }
    }

    private static int RunHeadlessDaemon(PipeDownController controller)
    {
        Console.WriteLine($"PipeDown {LinuxUpdater.GetDisplayVersion()} running in headless mode.");
        Console.WriteLine($"  Audio Server : {controller.ServerInfo.DisplayLabel}");
        Console.WriteLine($"  Physical Mic : {controller.ActiveInputSourceName ?? controller.ActiveInputSourceId ?? "(waiting)"}");
        Console.WriteLine($"  Virtual Mic  : {(controller.VirtualMic is { Success: true } ? controller.VirtualMic.SourceName : "(unavailable)")}");
        Console.WriteLine($"  IPC Socket   : {controller.Ipc.SocketPath}");
        Console.WriteLine("Press Ctrl+C or run `pipedown --quit` to stop.");

        using var exitEvent = new ManualResetEventSlim(false);
        controller.QuitRequested += () => exitEvent.Set();
        exitEvent.Wait();

        controller.Dispose();
        return 0;
    }

    private static bool TryMapCliIpcCommand(string[] args, out string? command)
    {
        command = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            switch (a)
            {
                case "--toggle-mute": command = "TOGGLE_MUTE"; return true;
                case "--mute": command = "MUTE"; return true;
                case "--unmute": command = "UNMUTE"; return true;
                case "--toggle-filter": command = "TOGGLE_FILTER"; return true;
                case "--toggle-mode": command = "TOGGLE_MODE"; return true;
                case "--toggle-whisper": command = "TOGGLE_WHISPER"; return true;
                case "--status": command = "STATUS"; return true;
                case "--show": command = "SHOW"; return true;
                case "--quit": command = "QUIT"; return true;
                case "--preset":
                    if (i + 1 < args.Length)
                    {
                        command = $"PRESET:{args[i + 1]}";
                        return true;
                    }
                    break;
            }
        }
        return false;
    }

    private static void PrintUsage()
    {
        Console.WriteLine($"""
PipeDown Linux {LinuxUpdater.GetDisplayVersion()} — 48 kHz AI Voice Filter & Room-Voice Blocker

Usage: pipedown [OPTION]

Launch Options:
  (no args)                 Launch PipeDown GUI (or focus existing window)
  --autostart, --minimized  Start quietly in the system tray
  --headless                Run audio filter daemon with no GUI (for systemd --user / TTY)
  --check                   Run the 17-part automated DSP, native lib, ONNX & IPC self-test

Live Control Commands (for Wayland / GNOME / KDE / Hyprland / Sway / i3 shortcuts):
  --toggle-mute             Toggle microphone mute across Discord & games
  --mute / --unmute         Explicitly mute or unmute microphone
  --toggle-filter           Toggle AI voice filtering on/off
  --toggle-mode             Switch between Any Voice (Shared PC) and My Voice (Voice Lock)
  --toggle-whisper          Toggle Late-Night Whisper Boost
  --preset <name>           Switch preset: polite | selective | muzzle
  --status                  Print live JSON telemetry from the running instance
  --show                    Restore and focus the PipeDown window
  --quit                    Cleanly stop PipeDown and restore your physical microphone

Info:
  -v, --version             Print PipeDown version
  -h, --help                Show this help text
""");
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
