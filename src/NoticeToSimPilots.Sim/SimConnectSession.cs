// Owns the SimConnect handle and one dispatch thread. Copies each message out of native memory and hands it to subscribers.
using System.Runtime.InteropServices;
using NoticeToSimPilots.Core;
using NoticeToSimPilots.Core.Abstractions;
using NoticeToSimPilots.Sim.Native;

namespace NoticeToSimPilots.Sim;

public sealed class SimConnectSession : IDisposable
{
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadWarnInterval = TimeSpan.FromSeconds(1);

    private readonly string _appName;
    private readonly object _sendGate = new();   // guards every native call and the handle
    private int _lastId = 99;
    private IntPtr _handle;                      // read and written only under _sendGate after Open
    private Thread? _thread;
    private volatile bool _running;
    private DateTime _lastReadWarnUtc = DateTime.MinValue;

    public SimConnectSession(string appName, string? dllPath)
    {
        _appName = appName;
        SimConnectNative.Configure(dllPath);
    }

    /// <summary>Raised on the dispatch thread with the receive id and a copy of the message bytes.</summary>
    public event Action<uint, byte[]>? MessageReceived;

    /// <summary>Raised on the dispatch thread when the simulator sends a Quit message.</summary>
    public event Action? Quit;

    public IntPtr Handle => _handle;

    /// <summary>Thread-safe allocator for request, define and event ids. Starts at 100.</summary>
    public uint NextId() => (uint)Interlocked.Increment(ref _lastId);

    public void Open()
    {
        int hr = SimConnectNative.SimConnect_Open(out _handle, _appName, IntPtr.Zero, 0, IntPtr.Zero, 0);
        if (hr != 0)
            throw new SimException($"SimConnect_Open failed: HRESULT 0x{(uint)hr:X8}. Is MSFS 2024 running with a flight loaded?");

        _running = true;
        _thread = new Thread(DispatchLoop) { IsBackground = true, Name = "SimConnect dispatch" };
        _thread.Start();
    }

    /// <summary>
    /// Runs one SimConnect call under a lock, throws SimException on a non-zero HRESULT, and returns the send id
    /// of that call (for matching later SIMCONNECT_RECV_EXCEPTION messages).
    /// </summary>
    public uint Call(Func<int> nativeCall, string what)
    {
        lock (_sendGate)
        {
            if (_handle == IntPtr.Zero) throw new SimException("SimConnect session is closed");
            int hr = nativeCall();
            if (hr != 0) throw new SimException($"{what} failed: HRESULT 0x{(uint)hr:X8}");
            int hr2 = SimConnectNative.SimConnect_GetLastSentPacketID(_handle, out uint sendId);
            if (hr2 != 0) throw new SimException($"GetLastSentPacketID failed after {what}: HRESULT 0x{(uint)hr2:X8}");
            return sendId;
        }
    }

    private void DispatchLoop()
    {
        while (_running)
        {
            byte[]? message;
            try
            {
                message = ReadNext();
            }
            catch (Exception ex)
            {
                if (!_running) break;
                WarnReadFailed(ex);
                Thread.Sleep(20);
                continue;
            }

            if (message == null)
            {
                Thread.Sleep(20);
                continue;
            }

            try
            {
                Route(message);
            }
            catch (Exception ex)
            {
                Log.Error($"SimConnect message handling failed: {ex.Message}");
            }
        }
    }

    private void WarnReadFailed(Exception ex)
    {
        DateTime now = DateTime.UtcNow;
        if (now - _lastReadWarnUtc < ReadWarnInterval) return;
        _lastReadWarnUtc = now;
        Log.Warn($"SimConnect read failed (will keep retrying): {ex.Message}");
    }

    /// <summary>Reads one message and copies it out of native memory. Returns null when there is nothing or the handle is closed.</summary>
    private byte[]? ReadNext()
    {
        lock (_sendGate)
        {
            if (_handle == IntPtr.Zero) return null;
            int hr = SimConnectNative.SimConnect_GetNextDispatch(_handle, out IntPtr data, out uint size);
            if (hr != 0 || data == IntPtr.Zero || size < 12) return null;

            var message = new byte[size];
            Marshal.Copy(data, message, 0, (int)size);
            return message;
        }
    }

    private void Route(byte[] message)
    {
        uint recvId = SimMessages.RecvId(message);
        if (recvId == SimMessages.RecvException && message.Length >= 20)
        {
            var (code, sendId) = SimMessages.ParseException(message);
            Log.Warn($"SimConnect exception {SimMessages.ExceptionName(code)} (code {code}, send id {sendId})");
        }

        var handlers = MessageReceived;
        if (handlers != null)
        {
            foreach (Action<uint, byte[]> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(recvId, message);
                }
                catch (Exception ex)
                {
                    Log.Error($"SimConnect subscriber failed on message {recvId}: {ex.Message}");
                }
            }
        }

        if (recvId == SimMessages.RecvQuit)
        {
            Log.Warn("Simulator quit");
            try
            {
                Quit?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Error($"SimConnect Quit subscriber failed: {ex.Message}");
            }
        }
    }

    public void Close()
    {
        _running = false;
        Thread? thread = _thread;
        if (thread != null && thread.IsAlive && Thread.CurrentThread != thread)
            thread.Join(JoinTimeout);

        // After the join (or timeout) no dispatch read can start: ReadNext sees the zeroed handle under the same lock.
        lock (_sendGate)
        {
            if (_handle == IntPtr.Zero) return;
            SimConnectNative.SimConnect_Close(_handle);
            _handle = IntPtr.Zero;
        }
    }

    public void Dispose() => Close();
}
