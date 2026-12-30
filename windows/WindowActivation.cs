using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace LiveCaptions;

internal static class WindowActivation
{
    private const byte Activate = 1;
    private const uint InheritHandle = 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);

    internal static void Run(string inheritedHandle)
    {
        if (!long.TryParse(inheritedHandle, NumberStyles.None, CultureInfo.InvariantCulture, out long value) || value <= 0)
            throw new ArgumentException("The caption window lease handle is invalid.", nameof(inheritedHandle));
        using var handle = new SafeFileHandle(new IntPtr(value), ownsHandle: true);
        // Keep the lease with the caption window even if it starts worker processes.
        if (!SetHandleInformation(handle, InheritHandle, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using var lease = new FileStream(handle, FileAccess.Read);
        lease.Position = 0;
        Span<byte> id = stackalloc byte[32];
        lease.ReadExactly(id);
        string endpoint = Encoding.ASCII.GetString(id);
        if (!Guid.TryParseExact(endpoint, "N", out _))
            throw new InvalidDataException("The caption window lease identifier is invalid.");

        using var pipe = new NamedPipeServerStream("VoiceBridge.Window." + endpoint, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var stop = new CancellationTokenSource();
        var app = new System.Windows.Application();
        var window = new CaptionsWindow();
        Task listener = ListenAsync(pipe, window, stop.Token);
        try { app.Run(window); }
        finally
        {
            stop.Cancel();
            listener.GetAwaiter().GetResult();
        }
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, CaptionsWindow window, CancellationToken stop)
    {
        var message = new byte[1];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(stop);
                request.CancelAfter(TimeSpan.FromMilliseconds(750));
                try
                {
                    if (await pipe.ReadAsync(message, request.Token).ConfigureAwait(false) != 1 || message[0] != Activate)
                        continue;
                    bool accepted = await window.Dispatcher.InvokeAsync(window.Reveal, DispatcherPriority.Loaded,
                        request.Token).Task.ConfigureAwait(false);
                    if (!accepted) continue;
                    await pipe.WriteAsync(message, request.Token).ConfigureAwait(false);
                    // Leave the reply available until the launcher has read it and closed its connection.
                    await pipe.ReadAsync(message, request.Token).ConfigureAwait(false);
                }
                catch (IOException) { }
                catch (OperationCanceledException) { }
                finally { pipe.Disconnect(); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
