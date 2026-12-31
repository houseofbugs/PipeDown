using Avalonia;
using PipeDown.Services;

namespace PipeDown;

internal enum CliIntent
{
    LaunchGui = 0,
    LaunchHeadless = 1,
    ShowHelp = 2,
    ShowVersion = 3,
    RunSelfCheck = 4,
    SendIpcCommand = 5,
    InvalidArguments = 6
}

internal sealed class ParsedCliArgs
{
    public CliIntent Intent { get; init; }
    public bool StartMinimizedToTray { get; init; }
    public string? IpcCommand { get; init; }
    public string? ErrorMessage { get; init; }
}

internal static class Program
{
    public static bool StartMinimizedToTray { get; private set; }
    public static PipeDownController? SharedController { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        var parsed = ParseCliArgs(args);

        switch (parsed.Intent)
        {
            case CliIntent.InvalidArguments:
                Console.Error.WriteLine($"Error: {parsed.ErrorMessage}");
                Console.Error.WriteLine("Run `pipedown --help` for valid options.");
                return 2;

            case CliIntent.ShowHelp:
                PrintUsage();
                return 0;

            case CliIntent.ShowVersion:
                Console.WriteLine($"PipeDown Linux {LinuxUpdater.GetDisplayVersion()}");
                return 0;

            case CliIntent.RunSelfCheck:
                return LinuxSelfCheck.Run();

            case CliIntent.SendIpcCommand:
                if (LinuxIpcService.TrySendCommand(parsed.IpcCommand!, out string resp))
                {
                    Console.WriteLine(resp);
                    return resp.StartsWith("ERROR:", StringComparison.Ordinal) ? 2 : 0;
                }
                Console.Error.WriteLine("PipeDown is not currently running.");
                return 1;
        }

        bool headless = parsed.Intent == CliIntent.LaunchHeadless;
        StartMinimizedToTray = parsed.StartMinimizedToTray;

        LinuxDiagnosticLogger.Info($"PipeDown Linux {LinuxUpdater.GetDisplayVersion()} starting (args=[{string.Join(' ', args)}], headless={headless}, session={LinuxDesktopServices.SessionTypeLabel}, de={LinuxDesktopServices.DesktopEnvironment}).");

        var controller = new PipeDownController { IsHeadlessMode = headless };
        if (!controller.Initialize())
        {
            var status = controller.LastIpcStartStatus;
            string? err = controller.Ipc.LastError;
            controller.Dispose(); // Safe: non-owner Dispose never touches routing, journal, or socket!

            if (status == IpcStartStatus.AlreadyOwnedByPrimary)
            {
                if (!headless)
                {
                    if (LinuxIpcService.TrySendCommand("SHOW", out string showResp) &&
                        showResp.StartsWith("ERROR:", StringComparison.Ordinal))
                    {
                        Console.Error.WriteLine(showResp);
                        return 1;
                    }
                }
                else
                {
                    Console.WriteLine("PipeDown is already running.");
                }
                return 0;
            }

            Console.Error.WriteLine($"PipeDown failed to initialize IPC: {err ?? "bind error"}");
            return 1;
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

    internal static ParsedCliArgs ParseCliArgs(string[] args)
    {
        if (args == null || args.Length == 0)
            return new ParsedCliArgs { Intent = CliIntent.LaunchGui };

        bool help = false;
        bool version = false;
        bool check = false;
        bool headless = false;
        bool minimized = false;
        string? ipcCmd = null;

        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i] ?? "";
            string a = raw.ToLowerInvariant();

            switch (a)
            {
                case "--help":
                case "-h":
                    help = true;
                    break;
                case "--version":
                case "-v":
                    version = true;
                    break;
                case "--check":
                    check = true;
                    break;
                case "--headless":
                    headless = true;
                    break;
                case "--autostart":
                case "--minimized":
                    minimized = true;
                    break;
                case "--toggle-mute":
                    if (ipcCmd != null) return Invalid("Multiple control commands cannot be combined.");
                    ipcCmd = "TOGGLE_MUTE";
                    break;
                case "--mute":
                    if (ipcCmd != null) return Invalid("Multiple control commands cannot be combined.");
                    ipcCmd = "MUTE";
                    break;
                case "--unmute":
                    if (ipcCmd != null) return Invalid("Multiple control commands cannot be combined.");
                    ipcCmd = "UNMUTE";
                    break;
                case "--toggle-filter":
                    if (ipcCmd != null) return Invalid("Multiple control commands cannot be combined.");
                    ipcCmd = "TOGGLE_FILTER";
                    break;
                case "--toggle-mode":
                    if (ipcCmd != null) return Invalid("Multiple control commands cannot be combined.");
                    ipcCmd = "TOGGLE_MODE";
                    break;
                case "--toggle-whisper":
                    if (ipcCmd != null) return Invalid("Multiple control commands cannot be combined.");
                    ipcCmd = "TOGGLE_WHISPER";
                    break;
                case "--status":
                    if (ipcCmd != null) return Invalid("Multiple control commands cannot be combined.");
                    ipcCmd = "STATUS";
                    break;
                case "--show":
                    if (ipcCmd != null) return Invalid("Multiple control commands cannot be combined.");
                    ipcCmd = "SHOW";
                    break;
                case "--quit":
                    if (ipcCmd != null) return Invalid("Multiple control commands cannot be combined.");
                    ipcCmd = "QUIT";
                    break;
                case "--preset":
                    if (ipcCmd != null) return Invalid("Multiple control commands cannot be combined.");
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
                        return Invalid("`--preset` requires a value: polite | selective | muzzle.");
                    string presetVal = args[++i].Trim().ToLowerInvariant();
                    if (presetVal is not ("polite" or "politenod" or "selective" or "selectivehearing" or "muzzle" or "fullmuzzle"))
                        return Invalid($"Unknown preset '{presetVal}'. Expected: polite | selective | muzzle.");
                    ipcCmd = $"PRESET:{presetVal}";
                    break;
                default:
                    return Invalid($"Unknown option '{raw}'.");
            }
        }

        int modeCount = (help ? 1 : 0) + (version ? 1 : 0) + (check ? 1 : 0) + (ipcCmd != null ? 1 : 0) + ((headless || minimized) ? 1 : 0);
        if (modeCount > 1)
            return Invalid("Conflicting command-line options were supplied.");

        if (headless && minimized)
            return Invalid("`--headless` cannot be combined with `--autostart` or `--minimized`.");

        if (help) return new ParsedCliArgs { Intent = CliIntent.ShowHelp };
        if (version) return new ParsedCliArgs { Intent = CliIntent.ShowVersion };
        if (check) return new ParsedCliArgs { Intent = CliIntent.RunSelfCheck };
        if (ipcCmd != null) return new ParsedCliArgs { Intent = CliIntent.SendIpcCommand, IpcCommand = ipcCmd };
        if (headless) return new ParsedCliArgs { Intent = CliIntent.LaunchHeadless };

        return new ParsedCliArgs
        {
            Intent = CliIntent.LaunchGui,
            StartMinimizedToTray = minimized
        };

        static ParsedCliArgs Invalid(string msg) => new() { Intent = CliIntent.InvalidArguments, ErrorMessage = msg };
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

    private static void PrintUsage()
    {
        Console.WriteLine($"""
PipeDown Linux {LinuxUpdater.GetDisplayVersion()} — 48 kHz AI Voice Filter & Room-Voice Blocker

Usage: pipedown [OPTION]

Launch Options:
  (no args)                 Launch PipeDown GUI (or focus existing window)
  --autostart, --minimized  Start quietly in the system tray
  --headless                Run audio filter daemon with no GUI (for systemd --user / TTY)
  --check                   Run the automated DSP, native lib, ONNX & IPC self-test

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
