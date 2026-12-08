// il2native: the boundary of .NET's browser WebSocket (upstream BrowserWebSocket, unchanged, calls this), over the host's
// WebSocket (SPEC section 10) instead of the browser runtime's JavaScript interop: each JSImport into INTERNAL.ws_* is an
// import of module il2native (ws_*), which the host implements as the browser runtime's web-socket.ts does. A promise is
// a host operation (Il2Native.Runtime.HostOps): an import that starts one answers 1 when it is already resolved (the
// browser runtime's null promise, "finished synchronously") and 0 when the operation's completion will settle it; a
// rejected promise faults with the stock JSException, whose message is the JavaScript error's toString(). The
// WebSocket is a handle of the host's.
using System.Buffers;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Il2Native.Runtime;

namespace System.Runtime.InteropServices.JavaScript
{
    /// <summary>A host object (the WebSocket): its handle. (The library's own; the stock JSObject proxies the browser
    /// runtime's objects.) Disposing it releases the handle, as releasing a proxy does: the socket itself stays as it is.</summary>
    internal sealed class JSObject : IDisposable
    {
        internal readonly int Handle;
        internal JSObject(int handle) => Handle = handle;
        public bool IsDisposed { get; private set; }
        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            System.Net.WebSockets.BrowserInterop.Release(Handle);
        }
    }

    internal static class CancelablePromise
    {
        /// <summary>As the browser runtime's: a pending promise is rejected with "Error: OperationCanceledException"; a
        /// completed one is left as it is; a task that is no promise is an error.</summary>
        public static void CancelPromise(Task promise)
        {
            if (promise.IsCompleted) return;
            if (!HostOps.Cancel(promise, "Error: OperationCanceledException") && !promise.IsCompleted)
                throw new InvalidOperationException("Expected Task converted from JS Promise");
        }
    }
}

namespace System.Net.WebSockets
{
    internal static unsafe partial class BrowserInterop
    {
        internal static void Release(int handle) => Platform.WebSocket.Release(handle);

        static string? Text(int ws, bool description)
        {
            int n = description ? Platform.WebSocket.CloseDescription(ws, null, 0) : Platform.WebSocket.Protocol(ws, null, 0);
            if (n < 0) return null;
            if (n == 0) return "";
            var s = new string('\0', n);
            fixed (char* p = s) { if (description) Platform.WebSocket.CloseDescription(ws, p, n); else Platform.WebSocket.Protocol(ws, p, n); }
            return s;
        }

        public static string? GetProtocol(JSObject? webSocket)
        {
            if (webSocket == null || webSocket.IsDisposed)
            {
                return null;
            }
            return Text(webSocket.Handle, false);
        }

        public static WebSocketCloseStatus? GetCloseStatus(JSObject? webSocket)
        {
            if (webSocket == null || webSocket.IsDisposed)
            {
                return null;
            }
            int status = Platform.WebSocket.CloseStatus(webSocket.Handle);
            if (status < 0)
            {
                return null;
            }
            return (WebSocketCloseStatus)status;
        }

        public static string? GetCloseStatusDescription(JSObject? webSocket)
        {
            if (webSocket == null || webSocket.IsDisposed)
            {
                return null;
            }
            return Text(webSocket.Handle, true);
        }

        public static int GetReadyState(JSObject? webSocket)
        {
            if (webSocket == null || webSocket.IsDisposed)
            {
                return -1;
            }

            return WebSocketGetState(webSocket);
        }

        public static int WebSocketGetState(JSObject webSocket) => Platform.WebSocket.State(webSocket.Handle);

        public static JSObject WebSocketCreate(string uri, string?[]? subProtocols, IntPtr responseStatusPtr)
        {
            char[]? block = null;
            if (subProtocols != null)
            {
                int n = 1;
                foreach (var s in subProtocols) n += 1 + (s?.Length ?? 0);
                block = new char[n];
                int k = 0;
                block[k++] = (char)subProtocols.Length;
                foreach (var s in subProtocols) { block[k++] = (char)(s?.Length ?? 0); s?.CopyTo(0, block, k, s.Length); k += s?.Length ?? 0; }
            }
            const int ErrSize = 1024;
            char* err = stackalloc char[ErrSize];
            int h;
            fixed (char* u = uri) fixed (char* b = block)
                h = Platform.WebSocket.Create(u, uri.Length, b, block?.Length ?? -1, (int*)responseStatusPtr, err, ErrSize);
            if (h < 0) throw new JSException(new string(err, 0, Math.Min(-h - 1, ErrSize)));
            return new JSObject(h);
        }

        public static unsafe JSObject UnsafeCreate(string uri, string?[]? subProtocols, MemoryHandle responseHandle)
        {
            return WebSocketCreate(uri, subProtocols, (IntPtr)responseHandle.Pointer);
        }

        /// <summary>A promise the host settles (null: it was resolved at once).</summary>
        static Task? Promise(int op, int started, Task<int> task)
        {
            if (started == 1)
            {
                HostOps.Forget(op);
                return null;
            }
            return task;
        }

        static int Begin(out Task<int> task) => HostOps.Begin(out task, static m => new JSException(m));

        public static Task WebSocketOpen(JSObject webSocket)
        {
            int op = Begin(out var task);
            Platform.WebSocket.Open(webSocket.Handle, op);
            return task;
        }

        public static Task? WebSocketSend(JSObject webSocket, IntPtr bufferPtr, int bufferLength, int messageType, bool endOfMessage)
        {
            int op = Begin(out var task);
            return Promise(op, Platform.WebSocket.Send(webSocket.Handle, op, (byte*)bufferPtr, bufferLength, messageType, endOfMessage ? 1 : 0), task);
        }

        public static unsafe Task? UnsafeSend(JSObject jsWs, MemoryHandle pinBuffer, int length, WebSocketMessageType messageType, bool endOfMessage)
        {
            return WebSocketSend(jsWs, (IntPtr)pinBuffer.Pointer, length, (int)messageType, endOfMessage);
        }

        public static Task? WebSocketReceive(JSObject webSocket, IntPtr bufferPtr, int bufferLength)
        {
            int op = Begin(out var task);
            return Promise(op, Platform.WebSocket.Receive(webSocket.Handle, op, (byte*)bufferPtr, bufferLength), task);
        }

        public static unsafe Task? ReceiveUnsafe(JSObject jsWs, MemoryHandle pinBuffer, int length)
        {
            return WebSocketReceive(jsWs, (IntPtr)pinBuffer.Pointer, length);
        }

        public static Task? WebSocketClose(JSObject webSocket, int code, string? reason, bool waitForCloseReceived)
        {
            int op = Begin(out var task);
            const int ErrSize = 1024;
            char* err = stackalloc char[ErrSize];
            int started;
            fixed (char* r = reason) started = Platform.WebSocket.Close(webSocket.Handle, op, code, r, reason?.Length ?? -1, waitForCloseReceived ? 1 : 0, err, ErrSize);
            if (started < 0)
            {
                HostOps.Forget(op);
                throw new JSException(new string(err, 0, Math.Min(-started - 1, ErrSize)));
            }
            return Promise(op, started, task);
        }

        public static void WebSocketAbort(JSObject webSocket) => Platform.WebSocket.Abort(webSocket.Handle);
    }
}
