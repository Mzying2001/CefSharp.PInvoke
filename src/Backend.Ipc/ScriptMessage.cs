using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Globalization;

namespace Backend.Ipc
{
    internal enum ScriptMessageKind
    {
        ContextCreated = 1,
        ContextReleased = 2,
        Evaluate = 3,
        Result = 4,
        RefreshContext = 5,
        Cancel = 6,
        Bind = 7,
        BindingResult = 8,
        ObjectsBound = 9,
        Invoke = 10,
        ExecuteCallback = 11,
        ReleaseCallback = 12,
        FocusedNode = 13,
        UncaughtException = 14,
        JavascriptMessage = 15
    }

    internal readonly struct ScriptContext(int browserId, string frameId, Guid generation)
    {
        internal int BrowserId { get; } = browserId;
        internal string FrameId { get; } = frameId;

        // The renderer assigns a new generation for each V8 context so late messages cannot affect its replacement in the same frame.
        internal Guid Generation { get; } = generation;
    }

    internal static unsafe class ScriptMessage
    {
        private const string Name = "Backend.Renderer.Script";
        internal const int HeaderSize = 5;

        internal static void Send(nint frame, cef_process_id_t target, ScriptMessageKind kind, ScriptContext context,
            int payloadSize = 0, Action<MessageList>? write = null)
        {
            using var message = Create();
            message.Use(pointer =>
            {
                using (var list = RendererReadyMessage.GetArguments(pointer))
                {
                    list.Use(arguments =>
                    {
                        var values = new MessageList(arguments);
                        values.Resize(HeaderSize + payloadSize);
                        values.SetInt(0, RendererReadyMessage.Version);
                        values.SetInt(1, (int)kind);
                        values.SetInt(2, context.BrowserId);
                        values.SetString(3, context.FrameId);
                        values.SetString(4, context.Generation.ToString("N"));
                        write?.Invoke(values);
                        return 0;
                    });
                }
                // The message contents and the added reference transfer to CEF.
                CefReference.AddRef(pointer);
                ((cef_frame_t*)frame)->send_process_message_fn(frame, target, pointer);
                return 0;
            });
        }

        private static CefReference Create()
        {
            fixed (char* text = Name)
            {
                var name = CefStrings.Borrow(text, Name.Length);
                return CefReference.Take(NativeMethods.cef_process_message_create((nint)(&name)));
            }
        }

        internal static bool TryRead(nint browser, nint frame, nint message,
            Action<ScriptMessageKind, ScriptContext, MessageList> receive)
        {
            if (CefStrings.TakeUserFree(((cef_process_message_t*)message)->get_name_fn(message)) != Name)
            {
                return false;
            }

            using var arguments = RendererReadyMessage.GetArguments(message);
            arguments.Use(pointer =>
            {
                var list = new MessageList(pointer);
                int version = list.Int(0);
                if (version != RendererReadyMessage.Version)
                {
                    throw new InvalidOperationException(
                        $"Renderer protocol version mismatch. Expected {RendererReadyMessage.Version}, got {version}.");
                }
                var kind = (ScriptMessageKind)list.Int(1);
                int browserId = list.Int(2);
                string frameId = list.String(3);
                if (browser == 0 || frame == 0 || browserId != CefBrowser.Identifier(browser) ||
                    frameId.Length == 0 || frameId != RendererReadyMessage.FrameIdentifier(frame) ||
                    !Guid.TryParseExact(list.String(4), "N", out var generation) ||
                    (kind == ScriptMessageKind.RefreshContext) != (generation == Guid.Empty))
                {
                    throw new InvalidOperationException("Script message does not match the originating CEF browser and frame.");
                }
                receive(kind, new ScriptContext(browserId, frameId, generation), list);
                return 0;
            });
            return true;
        }

        internal static long ReadRequestId(MessageList list) => ReadId(list, HeaderSize);

        internal static long ReadId(MessageList list, int index)
        {
            if (!long.TryParse(list.String(index), NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            {
                throw new InvalidOperationException("Invalid CEF script request ID.");
            }
            return id;
        }

        internal static void WriteRequestId(MessageList list, long id) =>
            WriteId(list, HeaderSize, id);

        internal static void WriteId(MessageList list, int index, long id) =>
            list.SetString(index, id.ToString(CultureInfo.InvariantCulture));
    }

    // The caller owns the native list reference for the entire read or write.
    internal readonly unsafe struct MessageList(nint self)
    {
        private cef_list_value_t* List => (cef_list_value_t*)self;
        internal int Count => checked((int)List->get_size_fn(self));
        internal cef_value_type_t Type(int index) => index < Count
            ? List->get_type_fn(self, (nuint)index)
            : cef_value_type_t.VTYPE_INVALID;

        internal void Resize(int count) => Written(List->set_size_fn(self, (nuint)count));
        internal void SetNull(int index) => Written(List->set_null_fn(self, (nuint)index));
        internal void SetInt(int index, int value) => Written(List->set_int_fn(self, (nuint)index, value));
        internal void SetBool(int index, bool value) => Written(List->set_bool_fn(self, (nuint)index, value ? 1 : 0));
        internal void SetDouble(int index, double value) => Written(List->set_double_fn(self, (nuint)index, value));

        internal void SetString(int index, string value)
        {
            fixed (char* buffer = value)
            {
                var text = CefStrings.Borrow(buffer, value.Length);
                Written(List->set_string_fn(self, (nuint)index, (nint)(&text)));
            }
        }

        internal void SetList(int index, int count, Action<MessageList> write)
        {
            nint parent = self;
            using var child = CefReference.Take(NativeMethods.cef_list_value_create());
            child.Use(pointer =>
            {
                var values = new MessageList(pointer);
                values.Resize(count);
                write(values);
                CefReference.AddRef(pointer);
                Written(((cef_list_value_t*)parent)->set_list_fn(parent, (nuint)index, pointer));
                return 0;
            });
        }

        internal int Int(int index)
        {
            Require(index, cef_value_type_t.VTYPE_INT);
            return List->get_int_fn(self, (nuint)index);
        }

        internal bool Bool(int index)
        {
            Require(index, cef_value_type_t.VTYPE_BOOL);
            return List->get_bool_fn(self, (nuint)index) != 0;
        }

        internal double Double(int index)
        {
            Require(index, cef_value_type_t.VTYPE_DOUBLE);
            return List->get_double_fn(self, (nuint)index);
        }

        internal string String(int index)
        {
            Require(index, cef_value_type_t.VTYPE_STRING);
            return CefStrings.TakeUserFree(List->get_string_fn(self, (nuint)index)) ?? string.Empty;
        }

        internal T ReadList<T>(int index, Func<MessageList, T> read)
        {
            Require(index, cef_value_type_t.VTYPE_LIST);
            using var child = CefReference.Take(List->get_list_fn(self, (nuint)index));
            return child.Use(pointer => read(new MessageList(pointer)));
        }

        private void Require(int index, cef_value_type_t type)
        {
            if (Type(index) != type)
            {
                throw new InvalidOperationException($"Invalid CEF script message value at index {index}.");
            }
        }

        private static void Written(int result)
        {
            if (result == 0)
            {
                throw new InvalidOperationException("CEF could not write the script message.");
            }
        }
    }
}
