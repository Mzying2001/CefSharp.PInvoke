using Backend.Cef;
using Backend.Cef.Interop;
using CefSharp.Enums;
using CefSharp.Structs;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace CefSharp.Core
{
    public sealed partial class ManagedCefBrowserAdapter
    {
        private unsafe nint CreateFocusHandler()
        {
            if (IsDisposed || control.FocusHandler == null) { return 0; }
            nint self = CefCallbackObject.Create<cef_focus_handler_t>(new Interaction(this));
            var handler = (cef_focus_handler_t*)self;
            handler->on_got_focus = Marshal.GetFunctionPointerForDelegate(GotFocus);
            handler->on_set_focus = Marshal.GetFunctionPointerForDelegate(SetFocus);
            handler->on_take_focus = Marshal.GetFunctionPointerForDelegate(TakeFocus);
            return self;
        }

        private unsafe nint CreateKeyboardHandler()
        {
            if (IsDisposed || control.KeyboardHandler == null) { return 0; }
            nint self = CefCallbackObject.Create<cef_keyboard_handler_t>(new Interaction(this));
            var handler = (cef_keyboard_handler_t*)self;
            handler->on_pre_key_event = Marshal.GetFunctionPointerForDelegate(PreKey);
            handler->on_key_event = Marshal.GetFunctionPointerForDelegate(Key);
            return self;
        }

        private unsafe nint CreateAudioHandler()
        {
            if (IsDisposed || control.AudioHandler == null) { return 0; }
            nint self = CefCallbackObject.Create<cef_audio_handler_t>(new Interaction(this));
            var handler = (cef_audio_handler_t*)self;
            handler->get_audio_parameters = Marshal.GetFunctionPointerForDelegate(GetAudio);
            handler->on_audio_stream_started = Marshal.GetFunctionPointerForDelegate(AudioStarted);
            handler->on_audio_stream_packet = Marshal.GetFunctionPointerForDelegate(AudioPacket);
            handler->on_audio_stream_stopped = Marshal.GetFunctionPointerForDelegate(AudioStopped);
            handler->on_audio_stream_error = Marshal.GetFunctionPointerForDelegate(AudioError);
            return self;
        }

        private delegate void TakeFocusEvent(nint self, nint browser, int next);
        private delegate int SetFocusEvent(nint self, nint browser, int source);
        private static readonly BrowserEvent GotFocus = (self, browser) =>
            DispatchInteraction(self, browser, "got focus", (view, target) =>
            {
                view.FocusHandler?.OnGotFocus(view, target);
                return false;
            });
        private static readonly SetFocusEvent SetFocus = (self, browser, source) =>
            DispatchInteraction(self, browser, "set focus", (view, target) =>
                view.FocusHandler?.OnSetFocus(view, target, (CefFocusSource)source) == true);
        private static readonly TakeFocusEvent TakeFocus = (self, browser, next) =>
            DispatchInteraction(self, browser, "take focus", (view, target) =>
            {
                view.FocusHandler?.OnTakeFocus(view, target, next != 0);
                return false;
            });

        private delegate int KeyCallback(nint self, nint browser, nint key, nint osEvent);
        private delegate int PreKeyCallback(nint self, nint browser, nint key, nint osEvent, nint shortcut);
        private static readonly KeyCallback Key = (self, browser, key, _) => DispatchKey(self, browser, key, 0);
        private static readonly PreKeyCallback PreKey = (self, browser, key, _, shortcut) => DispatchKey(self, browser, key, shortcut);
        private static unsafe int DispatchKey(nint self, nint browser, nint key, nint shortcut) =>
            DispatchInteraction(self, browser, "keyboard", (view, target) =>
            {
                if (view.KeyboardHandler is not IKeyboardHandler handler) { return false; }
                var value = *(cef_key_event_t*)key;
                if (shortcut == 0)
                    return handler.OnKeyEvent(view, target, (KeyType)value.type, value.windows_key_code,
                        value.native_key_code, (CefEventFlags)value.modifiers, value.is_system_key != 0);
                bool isShortcut = *(int*)shortcut != 0;
                bool handled = handler.OnPreKeyEvent(view, target, (KeyType)value.type, value.windows_key_code,
                    value.native_key_code, (CefEventFlags)value.modifiers, value.is_system_key != 0, ref isShortcut);
                *(int*)shortcut = isShortcut ? 1 : 0;
                return handled;
            });

        private delegate int AudioParamsCallback(nint self, nint browser, nint parameters);
        private delegate void AudioStartCallback(nint self, nint browser, nint parameters, int channels);
        private delegate void AudioPacketCallback(nint self, nint browser, nint data, int frames, long pts);
        private delegate void AudioErrorCallback(nint self, nint browser, nint message);
        private static unsafe AudioParameters ReadAudio(nint pointer)
        {
            var value = (cef_audio_parameters_t*)pointer;
            return new AudioParameters
            {
                ChannelLayout = (ChannelLayout)value->channel_layout,
                SampleRate = value->sample_rate,
                FramesPerBuffer = value->frames_per_buffer
            };
        }

        private static readonly AudioParamsCallback GetAudio = ConfigureAudio;
        private static unsafe int ConfigureAudio(nint self, nint browser, nint parameters) =>
            DispatchInteraction(self, browser, "audio parameters", (view, target) =>
            {
                var options = ReadAudio(parameters);
                if (view.AudioHandler?.GetAudioParameters(view, target, ref options) != true) { return false; }
                var value = (cef_audio_parameters_t*)parameters;
                value->channel_layout = (cef_channel_layout_t)options.ChannelLayout;
                value->sample_rate = options.SampleRate;
                value->frames_per_buffer = options.FramesPerBuffer;
                return true;
            });

        private static readonly AudioStartCallback AudioStarted = (self, browser, parameters, channels) =>
            DispatchInteraction(self, browser, "audio start", (view, target) =>
            {
                view.AudioHandler?.OnAudioStreamStarted(view, target, ReadAudio(parameters), channels);
                return false;
            });
        private static readonly AudioPacketCallback AudioPacket = (self, browser, data, frames, pts) =>
            DispatchInteraction(self, browser, "audio packet", (view, target) =>
            {
                view.AudioHandler?.OnAudioStreamPacket(view, target, data, frames, pts);
                return false;
            });
        private static readonly BrowserEvent AudioStopped = (self, browser) =>
            DispatchInteraction(self, browser, "audio stop", (view, target) =>
            {
                view.AudioHandler?.OnAudioStreamStopped(view, target);
                return false;
            });
        private static readonly AudioErrorCallback AudioError = (self, browser, message) =>
            DispatchInteraction(self, browser, "audio error", (view, target) =>
            {
                view.AudioHandler?.OnAudioStreamError(view, target, Text(message));
                return false;
            });
    }
}
