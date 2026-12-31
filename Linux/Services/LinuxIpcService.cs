using System.Net.Sockets;
using System.Text;

namespace PipeDown.Services;

/// <summary>
/// Single-instance guard and instant Unix Domain Socket CLI controller ($XDG_RUNTIME_DIR/pipedown.sock).
/// Allows Linux desktop/WM users (GNOME, KDE, Hyprland, Sway, i3, dwm) and shell scripts to control
/// the running PipeDown instance with zero latency:
///   pipedown --toggle-mute | --mute | --unmute | --toggle-filter | --toggle-mode | --toggle-whisper
///   pipedown --preset polite|selective|muzzle | --status | --show | --quit
/// </summary>
public sealed class LinuxIpcService : IDisposable
{
    private readonly string _socketPath;
    private Socket? _listener;
    private CancellationTokenSource? _cts;
    private Thread? _acceptThread;
    private Func<string, string>? _handler;

    public string SocketPath => _socketPath;

    public static string GetDefaultSocketPath()
    {
        string? runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtimeDir) && Directory.Exists(runtimeDir))
            return Path.Combine(runtimeDir, "pipedown.sock");

        string userTag = string.IsNullOrWhiteSpace(Environment.UserName) ? "user" : Environment.UserName;
        return Path.Combine(Path.GetTempPath(), $"pipedown-{userTag}.sock");
    }

    public LinuxIpcService(string? overrideSocketPath = null)
    {
        _socketPath = string.IsNullOrWhiteSpace(overrideSocketPath) ? GetDefaultSocketPath() : overrideSocketPath;
    }

    /// <summary>
    /// Attempts to send a command to an already-running PipeDown instance.
    /// Returns true if an active instance received the command and replied.
    /// </summary>
    public static bool TrySendCommand(string command, out string response, string? overrideSocketPath = null, int timeoutMs = 1500)
    {
        response = "";
        string path = string.IsNullOrWhiteSpace(overrideSocketPath) ? GetDefaultSocketPath() : overrideSocketPath;
        if (!File.Exists(path))
            return false;

        try
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            client.ReceiveTimeout = timeoutMs;
            client.SendTimeout = timeoutMs;
            client.Connect(new UnixDomainSocketEndPoint(path));

            byte[] payload = Encoding.UTF8.GetBytes((command ?? "").Trim() + "\n");
            client.Send(payload);

            var ms = new MemoryStream();
            byte[] buf = new byte[4096];
            int n;
            while ((n = client.Receive(buf)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > 64 * 1024)
                    break;
            }
            response = Encoding.UTF8.GetString(ms.ToArray()).Trim();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Starts listening on the Unix Domain Socket. Returns false if another live instance already owns it.
    /// </summary>
    public bool TryStartServer(Func<string, string> commandHandler)
    {
        _handler = commandHandler;

        // Probe existing socket — if a live instance responds to PING, do not steal the socket!
        if (File.Exists(_socketPath))
        {
            if (TrySendCommand("PING", out string pong, _socketPath, timeoutMs: 400) &&
                pong.StartsWith("PONG", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Stale socket file left over after SIGKILL / power loss -> safe to clean up
            try { File.Delete(_socketPath); } catch { }
        }

        try
        {
            string? dir = Path.GetDirectoryName(_socketPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            sock.Bind(new UnixDomainSocketEndPoint(_socketPath));
            sock.Listen(8);

            // Restrict socket permissions to current user only (0600)
            try
            {
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }

            _listener = sock;
            _cts = new CancellationTokenSource();
            _acceptThread = new Thread(AcceptLoop)
            {
                Name = "PipeDown-IPC-Server",
                IsBackground = true
            };
            _acceptThread.Start();
            return true;
        }
        catch (Exception ex)
        {
            LinuxDiagnosticLogger.Warn($"IPC server failed to bind '{_socketPath}': {ex.Message}");
            return false;
        }
    }

    private void AcceptLoop()
    {
        var token = _cts?.Token ?? CancellationToken.None;
        while (!token.IsCancellationRequested && _listener != null)
        {
            try
            {
                using Socket client = _listener.Accept();
                client.ReceiveTimeout = 1000;
                client.SendTimeout = 1000;

                byte[] buf = new byte[1024];
                int n = client.Receive(buf);
                if (n <= 0)
                    continue;

                string cmd = Encoding.UTF8.GetString(buf, 0, n).Trim();
                int nl = cmd.IndexOf('\n');
                if (nl >= 0) cmd = cmd[..nl].Trim();

                string reply;
                if (string.Equals(cmd, "PING", StringComparison.OrdinalIgnoreCase))
                {
                    reply = "PONG";
                }
                else
                {
                    try
                    {
                        reply = _handler?.Invoke(cmd) ?? "OK";
                    }
                    catch (Exception ex)
                    {
                        reply = $"ERROR:{ex.Message}";
                    }
                }

                byte[] respBytes = Encoding.UTF8.GetBytes(reply + "\n");
                client.Send(respBytes);
                try { client.Shutdown(SocketShutdown.Both); } catch { }
            }
            catch (SocketException)
            {
                if (token.IsCancellationRequested)
                    break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch { }
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Dispose(); } catch { }
        _listener = null;
        try { _acceptThread?.Join(500); } catch { }
        _acceptThread = null;
        try
        {
            if (File.Exists(_socketPath))
                File.Delete(_socketPath);
        }
        catch { }
        _cts?.Dispose();
        _cts = null;
    }
}
