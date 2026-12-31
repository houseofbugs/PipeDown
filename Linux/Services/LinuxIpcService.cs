using System.Net.Sockets;
using System.Text;

namespace PipeDown.Services;

public enum IpcStartStatus
{
    Started = 0,
    AlreadyOwnedByPrimary = 1,
    BindError = 2
}

/// <summary>
/// Exclusive per-user single-instance lock + framed Unix Domain Socket IPC controller.
/// - Acquires an exclusive advisory FileStream lock ($XDG_RUNTIME_DIR/pipedown.lock) BEFORE
///   touching any socket path or audio subsystem, and retains it until shutdown cleanup completes.
/// - Only the lock owner may remove a stale socket path or unlink its own socket on Dispose.
/// - Uses bounded newline-delimited framing with full send/receive loops so split TCP/Unix reads
///   never corrupt commands or truncate replies.
/// </summary>
public sealed class LinuxIpcService : IDisposable
{
    public const int MaxRequestBytes = 4096;
    public const int MaxResponseBytes = 65536;

    private readonly string _socketPath;
    private readonly string _lockPath;
    private FileStream? _instanceLockStream;
    private Socket? _listener;
    private CancellationTokenSource? _cts;
    private Thread? _acceptThread;
    private Func<string, string>? _handler;
    private bool _ownsLock;
    private bool _ownsSocket;
    private bool _disposed;

    public string SocketPath => _socketPath;
    public string LockPath => _lockPath;
    public bool OwnsPrimaryInstance => _ownsLock && _ownsSocket;
    public string? LastError { get; private set; }

    public static string GetDefaultRuntimeDirectory()
    {
        string? runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtimeDir) && Directory.Exists(runtimeDir))
            return runtimeDir;

        string userTag = string.IsNullOrWhiteSpace(Environment.UserName) ? "user" : Environment.UserName;
        string privateFallback = Path.Combine(Path.GetTempPath(), $"pipedown-runtime-{userTag}");
        try
        {
            Directory.CreateDirectory(privateFallback);
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(privateFallback, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch { }
        return privateFallback;
    }

    public static string GetDefaultSocketPath() => Path.Combine(GetDefaultRuntimeDirectory(), "pipedown.sock");

    public LinuxIpcService(string? overrideSocketPath = null)
    {
        _socketPath = string.IsNullOrWhiteSpace(overrideSocketPath) ? GetDefaultSocketPath() : overrideSocketPath;
        _lockPath = _socketPath + ".lock";
    }

    /// <summary>
    /// Sends a single newline-delimited command and reads the complete bounded response.
    /// Loops on partial sends and receives so fragmented stream chunks are always handled cleanly.
    /// </summary>
    public static bool TrySendCommand(string command, out string response, string? overrideSocketPath = null, int timeoutMs = 2000)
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

            string sanitized = (command ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            byte[] payload = Encoding.UTF8.GetBytes(sanitized + "\n");
            if (!SendAll(client, payload))
                return false;

            if (!TryReceiveAllResponse(client, MaxResponseBytes, timeoutMs, out response))
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryStartServer(Func<string, string> commandHandler)
        => TryStartServerDetailed(commandHandler) == IpcStartStatus.Started;

    /// <summary>
    /// Acquires the exclusive per-user lock and binds the Unix domain socket.
    /// Never removes a socket owned by another running process.
    /// </summary>
    public IpcStartStatus TryStartServerDetailed(Func<string, string> commandHandler)
    {
        _handler = commandHandler;
        LastError = null;

        // 1. Acquire exclusive per-user advisory lock FIRST (atomic single-owner election!)
        try
        {
            string? dir = Path.GetDirectoryName(_lockPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var fs = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(_lockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }

            try
            {
                fs.SetLength(0);
                byte[] pidBytes = Encoding.UTF8.GetBytes($"{Environment.ProcessId}\n");
                fs.Write(pidBytes);
                fs.Flush(flushToDisk: true);
            }
            catch { }

            _instanceLockStream = fs;
            _ownsLock = true;
        }
        catch (IOException)
        {
            // Another live PipeDown process holds the exclusive lock!
            LastError = "Another PipeDown instance is already running.";
            return IpcStartStatus.AlreadyOwnedByPrimary;
        }
        catch (Exception ex)
        {
            LastError = $"Unable to acquire instance lock '{_lockPath}': {ex.Message}";
            LinuxDiagnosticLogger.Warn(LastError);
            return IpcStartStatus.BindError;
        }

        // 2. We now exclusively own the lock -> safe to unlink any stale leftover socket file
        Socket? sock = null;
        try
        {
            if (File.Exists(_socketPath))
                File.Delete(_socketPath);

            sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            sock.Bind(new UnixDomainSocketEndPoint(_socketPath));
            sock.Listen(16);

            try
            {
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }

            _listener = sock;
            _ownsSocket = true;
            _cts = new CancellationTokenSource();
            _acceptThread = new Thread(AcceptLoop)
            {
                Name = "PipeDown-IPC-Server",
                IsBackground = true
            };
            _acceptThread.Start();
            return IpcStartStatus.Started;
        }
        catch (Exception ex)
        {
            LastError = $"IPC server failed to bind '{_socketPath}': {ex.Message}";
            LinuxDiagnosticLogger.Warn(LastError);
            try { sock?.Dispose(); } catch { }
            ReleaseOwnedLockAndSocket();
            return IpcStartStatus.BindError;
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
                HandleClientConnection(client);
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

    private void HandleClientConnection(Socket client)
    {
        try
        {
            client.ReceiveTimeout = 1500;
            client.SendTimeout = 1500;

            if (!TryReceiveBoundedLine(client, MaxRequestBytes, 1500, out string cmd, out string? frameErr))
            {
                byte[] errBytes = Encoding.UTF8.GetBytes($"ERROR:{frameErr ?? "Invalid request frame"}\n");
                SendAll(client, errBytes);
                try { client.Shutdown(SocketShutdown.Both); } catch { }
                return;
            }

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
            SendAll(client, respBytes);
            try { client.Shutdown(SocketShutdown.Both); } catch { }
        }
        catch { }
    }

    internal static bool SendAll(Socket socket, ReadOnlySpan<byte> data)
    {
        int totalSent = 0;
        while (totalSent < data.Length)
        {
            int sent = socket.Send(data[totalSent..], SocketFlags.None);
            if (sent <= 0)
                return false;
            totalSent += sent;
        }
        return true;
    }

    internal static bool TryReceiveBoundedLine(Socket socket, int maxBytes, int deadlineMs, out string line, out string? error)
    {
        line = "";
        error = null;
        long deadlineTick = Environment.TickCount64 + deadlineMs;
        var ms = new MemoryStream();
        byte[] chunk = new byte[512];

        while (true)
        {
            long remaining = deadlineTick - Environment.TickCount64;
            if (remaining <= 0)
            {
                error = "Request timed out before newline terminator";
                return false;
            }

            socket.ReceiveTimeout = (int)Math.Clamp(remaining, 50, deadlineMs);
            int n;
            try
            {
                n = socket.Receive(chunk);
            }
            catch (SocketException)
            {
                error = "Socket receive timed out or reset";
                return false;
            }

            if (n <= 0)
            {
                error = "Incomplete command frame (EOF before newline)";
                return false;
            }

            for (int i = 0; i < n; i++)
            {
                byte b = chunk[i];
                if (b == (byte)'\n')
                {
                    line = Encoding.UTF8.GetString(ms.ToArray()).Trim();
                    if (string.IsNullOrEmpty(line))
                    {
                        error = "Empty command";
                        return false;
                    }
                    return true;
                }

                if (ms.Length >= maxBytes)
                {
                    error = $"Command exceeded maximum length ({maxBytes} bytes)";
                    return false;
                }

                ms.WriteByte(b);
            }
        }
    }

    private static bool TryReceiveAllResponse(Socket socket, int maxBytes, int deadlineMs, out string response)
    {
        response = "";
        long deadlineTick = Environment.TickCount64 + deadlineMs;
        var ms = new MemoryStream();
        byte[] buf = new byte[4096];

        while (true)
        {
            long remaining = deadlineTick - Environment.TickCount64;
            if (remaining <= 0)
                return false;

            socket.ReceiveTimeout = (int)Math.Clamp(remaining, 50, deadlineMs);
            int n;
            try
            {
                n = socket.Receive(buf);
            }
            catch (SocketException)
            {
                if (ms.Length > 0)
                    break;
                return false;
            }

            if (n <= 0)
                break;

            int allow = Math.Min(n, maxBytes - (int)ms.Length);
            if (allow > 0)
                ms.Write(buf, 0, allow);

            if (ms.Length >= maxBytes)
                break;
        }

        response = Encoding.UTF8.GetString(ms.ToArray()).Trim();
        return ms.Length > 0;
    }

    private void ReleaseOwnedLockAndSocket()
    {
        if (_ownsSocket)
        {
            _ownsSocket = false;
            try
            {
                if (File.Exists(_socketPath))
                    File.Delete(_socketPath);
            }
            catch { }
        }

        if (_ownsLock)
        {
            _ownsLock = false;
            try { _instanceLockStream?.Dispose(); } catch { }
            _instanceLockStream = null;
            try
            {
                if (File.Exists(_lockPath))
                    File.Delete(_lockPath);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts?.Cancel(); } catch { }
        try { _listener?.Dispose(); } catch { }
        _listener = null;
        try { _acceptThread?.Join(1000); } catch { }
        _acceptThread = null;
        try { _cts?.Dispose(); } catch { }
        _cts = null;

        // Only unlink socket & release lock if THIS instance actually acquired ownership!
        ReleaseOwnedLockAndSocket();
    }
}
