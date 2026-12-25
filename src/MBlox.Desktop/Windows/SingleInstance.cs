using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MBlox.Desktop.Windows;

// The mutex name is also checked by the existing installer. Ownership stays on the
// WPF dispatcher thread; the pipe handles activation without starting another UI.
internal sealed class SingleInstance : IDisposable
{
    internal const string MutexName = "MBloxRunning-00B175B8-40DA-43AF-835F-C0D83848AB08";
    private const int MaxPayload = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const string BrowserScheme = "roblox-player:";
    private readonly Mutex _mutex;
    private readonly string _pipe;
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;
    private bool _primary;
    private bool _disposed;

    internal enum ForwardResult { Delivered, NotConnected, Uncertain, Rejected }

    internal SingleInstance() : this(MutexName, DefaultPipeName()) { }

    internal SingleInstance(string mutexName, string pipeName)
    {
        _mutex = new Mutex(false, mutexName);
        _pipe = pipeName;
    }

    private static string DefaultPipeName()
    {
        using var process = Process.GetCurrentProcess();
        return $"MBloxActivation-00B175B8-40DA-43AF-835F-C0D83848AB08-{process.SessionId}";
    }

    internal bool TryBecomePrimary()
    {
        if (_primary) return true;
        try { return _primary = _mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return _primary = true; }
    }

    internal static bool IsBrowserLaunch(string? value) =>
        value is { Length: > 14 } &&
        value.StartsWith(BrowserScheme, StringComparison.OrdinalIgnoreCase) &&
        Encoding.UTF8.GetByteCount(value) <= MaxPayload &&
        !value.Any(c => char.IsControl(c) || c == '"');

    internal static bool TryReadArgs(string[] args, out string? uri)
    {
        uri = null;
        if (args.Length == 0) return true;
        if (args.Length != 1 || !IsBrowserLaunch(args[0])) return false;
        uri = args[0];
        return true;
    }

    internal void Listen(Action<string?> request)
    {
        if (!_primary) throw new InvalidOperationException("Only the primary instance can listen.");
        if (_listener != null) throw new InvalidOperationException("Activation listener already started.");
        _listener = Task.Run(() => ServeAsync(request, _stop.Token));
    }

    private async Task ServeAsync(Action<string?> request, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(_pipe, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                var token = deadline.Token;
                var header = new byte[4];
                await server.ReadExactlyAsync(header, token);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is < 0 or > MaxPayload) continue;
                var data = new byte[length];
                await server.ReadExactlyAsync(data, token);
                string? uri = length == 0 ? null : Utf8.GetString(data);
                if (uri != null && !IsBrowserLaunch(uri)) continue;
                token.ThrowIfCancellationRequested();
                request(uri);
                await server.WriteAsync(new byte[] { 1 }, token);
                await server.FlushAsync(token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or DecoderFallbackException
                or UnauthorizedAccessException or InvalidOperationException)
            {
                // Raw Roblox URLs can contain short-lived credentials. Never write them to logs.
                if (stop.IsCancellationRequested) return;
                try { await Task.Delay(50, stop); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    internal async Task<ForwardResult> ForwardAsync(string? uri, CancellationToken cancellation = default)
    {
        if (uri != null && !IsBrowserLaunch(uri)) return ForwardResult.NotConnected;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        bool sent = false;
        try
        {
            using var client = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(token).ConfigureAwait(false);
            // CurrentUserOnly prevents other users, but a different process run by
            // this user could create our pipe name. Never transmit browser credentials
            // unless the connected server is another instance of this executable.
            if (uri != null && !IsOwnExecutable(client)) return ForwardResult.Rejected;
            if (uri == null) PermitForeground(client);
            var data = uri == null ? Array.Empty<byte>() : Utf8.GetBytes(uri);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
            sent = true;
            await client.WriteAsync(header, token).ConfigureAwait(false);
            await client.WriteAsync(data, token).ConfigureAwait(false);
            await client.FlushAsync(token).ConfigureAwait(false);
            var ack = new byte[1];
            await client.ReadExactlyAsync(ack, token).ConfigureAwait(false);
            return ack[0] == 1 ? ForwardResult.Delivered : ForwardResult.Uncertain;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or EncoderFallbackException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            // Do not resend a browser request after a partial write or missing acknowledgement.
            return sent ? ForwardResult.Uncertain : ForwardResult.NotConnected;
        }
    }

    private static bool IsOwnExecutable(NamedPipeClientStream client)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid) || pid == 0) return false;
            using var server = Process.GetProcessById(checked((int)pid));
            var actual = server.MainModule?.FileName;
            var expected = Environment.ProcessPath;
            return !string.IsNullOrEmpty(actual) && !string.IsNullOrEmpty(expected) &&
                string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or
            UnauthorizedAccessException or NotSupportedException or OverflowException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void PermitForeground(NamedPipeClientStream client)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid) && pid != 0)
            AllowSetForegroundWindow(pid);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        if (_listener == null) _stop.Dispose();
        else _ = _listener.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
        if (_primary) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}