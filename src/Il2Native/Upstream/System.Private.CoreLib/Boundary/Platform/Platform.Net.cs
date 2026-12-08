// il2native: the WASM platform layer (Platform.cs): HTTP through the host's fetch and WebSockets through the host's sockets (System.Net.Http's and System.Net.WebSockets.Client's Boundary are over these).
using System;

namespace Il2Native.Runtime
{
    public static unsafe partial class Platform
    {
        /// <summary>The host's fetch: one controller per request.</summary>
        public static unsafe class Http
        {
            [Import("il2native", "http_create_controller")] public static extern int CreateController();
            [Import("il2native", "http_abort")] public static extern void Abort(int controller);
            [Import("il2native", "http_dispose")] public static extern void Dispose(int controller);
            /// <summary>Starts the fetch (operation op): the uri, the headers' and the options' names and values (string
            /// blocks; an option value is its JavaScript type's letter and its text), and the body (bodyLength -1: none;
            /// -2: streamed, through StreamWrite and StreamClose). 0, or minus 1 + the length of what it threw (in err).</summary>
            [Import("il2native", "http_fetch")] public static extern int Fetch(int controller, int op, char* uri, int uriLength, char* block, int blockLength, byte* body, int bodyLength, char* err, int errSize);
            /// <summary>Writes the part of a streamed body (operation op; the bytes are copied at once).</summary>
            [Import("il2native", "http_stream_write")] public static extern void StreamWrite(int controller, int op, byte* buffer, int length);
            /// <summary>Ends a streamed body (operation op).</summary>
            [Import("il2native", "http_stream_close")] public static extern void StreamClose(int controller, int op);
            /// <summary>Whether the host's fetch takes a streamed body (the browser runtime's test).</summary>
            [Import("il2native", "http_supports_streaming_request")] public static extern int SupportsStreamingRequest();
            [Import("il2native", "http_supports_streaming_response")] public static extern int SupportsStreamingResponse();
            [Import("il2native", "http_status")] public static extern int Status(int controller);
            /// <summary>The response's type (basic, cors, opaque...) into the buffer: its length in characters (-1: none).</summary>
            [Import("il2native", "http_type")] public static extern int Type(int controller, char* buffer, int size);
            /// <summary>The response's headers as a string block (names then values) into the buffer: its length in characters.</summary>
            [Import("il2native", "http_headers")] public static extern int Headers(int controller, char* buffer, int size);
            /// <summary>Reads the whole body (operation op, whose result is its length).</summary>
            [Import("il2native", "http_body_length")] public static extern void BodyLength(int controller, int op);
            /// <summary>The body read, into the buffer: the bytes copied.</summary>
            [Import("il2native", "http_body")] public static extern int Body(int controller, byte* buffer, int size);
            /// <summary>Reads the next part of a streamed body into the buffer (operation op, whose result is the bytes
            /// read: 0 at the end; the buffer is pinned until it completes).</summary>
            [Import("il2native", "http_stream_read")] public static extern void StreamRead(int controller, int op, byte* buffer, int size);
        }

        /// <summary>The host's WebSockets.</summary>
        public static unsafe class WebSocket
        {
            /// <summary>new WebSocket(uri, protocols) (protocols: a string block, null for none) whose receive status
            /// (count, type, end of message) the host writes at status: its handle, or minus the length of the error
            /// the constructor threw plus 1 (its text in err).</summary>
            [Import("il2native", "ws_create")] public static extern int Create(char* uri, int uriLength, char* protocols, int protocolsLength, int* status, char* err, int errSize);
            [Import("il2native", "ws_state")] public static extern int State(int ws);
            [Import("il2native", "ws_open")] public static extern int Open(int ws, int op);
            [Import("il2native", "ws_send")] public static extern int Send(int ws, int op, byte* buffer, int length, int messageType, int endOfMessage);
            [Import("il2native", "ws_receive")] public static extern int Receive(int ws, int op, byte* buffer, int length);
            /// <summary>(reason: null when reasonLength is -1; minus 1 + the length of what close threw, in err)</summary>
            [Import("il2native", "ws_close")] public static extern int Close(int ws, int op, int code, char* reason, int reasonLength, int waitForCloseReceived, char* err, int errSize);
            [Import("il2native", "ws_abort")] public static extern void Abort(int ws);
            /// <summary>The socket's protocol into the buffer: its length (-1: none).</summary>
            [Import("il2native", "ws_protocol")] public static extern int Protocol(int ws, char* buffer, int size);
            /// <summary>The close code received, -1 before the close.</summary>
            [Import("il2native", "ws_close_status")] public static extern int CloseStatus(int ws);
            /// <summary>The close reason received into the buffer: its length, -1 before the close.</summary>
            [Import("il2native", "ws_close_description")] public static extern int CloseDescription(int ws, char* buffer, int size);
            [Import("il2native", "ws_release")] public static extern void Release(int ws);
        }
    }
}
