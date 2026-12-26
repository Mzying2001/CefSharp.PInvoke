using CefSharp;
using CefSharp.Enums;
using CefSharp.Structs;
using System;
using Range = CefSharp.Structs.Range;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal static partial class ControlProbe
    {
        private static async Task InputAsync(IWebBrowser view, List<string> results)
        {
            var host = view.GetBrowser().GetHost();
            var ready = await view.EvaluateScriptAsync("""
                document.body.innerHTML='<input style="width:180px;height:50px">';
                window.field=document.querySelector('input');
                window.inputLog=[];
                for(const type of ['keydown','keyup','compositionstart','compositionend'])
                    field.addEventListener(type,e=>inputLog.push(type));
                field.focus(); document.activeElement===field
                """);
            Require(ready.Result is true, "editor focus");
            async Task Expect(string expression, string expected)
            {
                for (int i = 0; ; i++)
                {
                    var result = await view.EvaluateScriptAsync(expression);
                    if (result.Success && Equals(result.Result, expected)) return;
                    if (i == 100) throw new TimeoutException($"{view.GetType()} {expression}: expected {expected}, saw {result.Result} {result.Message}");
                    await Task.Delay(25);
                }
            }

            bool focused = view.Focus();
            Require(focused == (view is not CefSharp.OffScreen.ChromiumWebBrowser), "control focus " + view.GetType());
            // A focused WinForms HWND keeps native focus until another window takes it.
            host.SetFocus(false);
            await Expect("String(document.hasFocus())", host.WindowRenderingDisabled ? "false" : "true");
            host.SetFocus(true);
            await Expect("String(document.hasFocus())", "true");
            host.SendFocusEvent(false);
            await Expect("String(document.hasFocus())", host.WindowRenderingDisabled ? "false" : "true");
            host.SendFocusEvent(true);
            await Expect("String(document.hasFocus())", "true");
            await view.EvaluateScriptAsync("field.focus();true");
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    host.SendKeyEvent(-1, 'x', 0);
                    throw new InvalidOperationException("Accepted an unknown keyboard message");
                }
                catch (PlatformNotSupportedException) { }
            }
            host.SendKeyEvent(0x100, 'A', 0x1e0001);
            host.SendKeyEvent(0x102, 'a', 0x1e0001);
            host.SendKeyEvent(0x101, 'A', unchecked((int)0xc01e0001));
            const string state = "[field.value,field.selectionStart,field.selectionEnd,...inputLog].join(',')";
            await Expect(state, "a,1,1,keydown,keyup");
            host.SendKeyEvent(new KeyEvent { Type = KeyEventType.Char, WindowsKeyCode = 'b' });
            await Expect(state, "ab,2,2,keydown,keyup");
            results.Add("control.focus");
            results.Add("input.messages");
            results.Add("input.keyEvent");

            var invalid = new Range(-1, -1);
            var underline = new CompositionUnderline(new Range(0, 2), 0xff122334, 0, true);
            const string selection = "[field.value,field.selectionStart,field.selectionEnd].join(',')";
            if (host.WindowRenderingDisabled)
            {
                host.ImeSetComposition("ni", new[] { underline }, invalid, new Range(2, 2));
                await Expect(selection, "abni,4,4");
                host.ImeCommitText("你", invalid, 0);
                await Expect(selection, "ab你,3,3");
                host.ImeSetComposition("x", Array.Empty<CompositionUnderline>(), invalid, new Range(1, 1));
                await Expect(selection, "ab你x,4,4");
                host.ImeCancelComposition();
                await Expect(selection, "ab你,3,3");
                host.ImeSetComposition("好", Array.Empty<CompositionUnderline>(), invalid, new Range(1, 1));
                await Expect(selection, "ab你好,4,4");
                host.ImeFinishComposingText(false);
                const string cycle = ",compositionstart,compositionend";
                await Expect(state, "ab你好,4,4,keydown,keyup" + cycle + cycle + cycle);
            }
            else
            {
                // The HWND owns composition. These windowless calls must leave its editor intact.
                host.ImeSetComposition("ni", new[] { underline }, invalid, new Range(2, 2));
                await Expect(state, "ab,2,2,keydown,keyup");
                host.ImeCommitText("你", invalid, 0);
                await Expect(state, "ab,2,2,keydown,keyup");
                host.ImeCancelComposition();
                host.ImeFinishComposingText(false);
                host.SendKeyEvent(new KeyEvent { Type = KeyEventType.Char, WindowsKeyCode = 'c' });
                await Expect(state, "abc,3,3,keydown,keyup");
            }
            results.Add("input.composition");

            var pointer = await view.EvaluateScriptAsPromiseAsync("""
                document.body.innerHTML='<main style="height:4000px;touch-action:none"><button style="width:75px;height:60px">test</button></main>';
                window.moves=[]; window.touches=[]; window.captures=[]; window.wheels=[];
                addEventListener('pointermove',e=>moves.push([e.clientX,e.clientY,e.buttons].join('/')));
                addEventListener('wheel',e=>wheels.push([e.clientX,e.clientY,e.deltaY>0].join('/')));
                const button=document.querySelector('button');
                button.onpointerdown=e=>{if(e.pointerType==='mouse')button.setPointerCapture(e.pointerId)};
                for(const type of ['gotpointercapture','lostpointercapture'])
                    button.addEventListener(type,e=>{if(e.pointerType==='mouse')captures.push(type)});
                for(const type of ['pointerdown','pointerup'])
                    addEventListener(type,e=>{if(e.pointerType==='touch')touches.push([type,e.clientX,e.clientY].join('/'))});
                await new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r)));
                return document.elementFromPoint(30,25)===button;
                """, Timeout);
            Require(pointer.Result is true, "pointer hit test");
            var point = new MouseEvent(30, 25, CefEventFlags.None);
            host.SendMouseMoveEvent(point, false);
            await Expect("String(moves.includes('30/25/0'))", "true");
            host.SendMouseClickEvent(point, MouseButtonType.Left, false, 1);
            host.SendMouseMoveEvent(new MouseEvent(90, 25, CefEventFlags.LeftMouseButton), false);
            await Expect("captures.join(',')", "gotpointercapture");
            host.SendCaptureLostEvent();
            // Blink reports the DOM capture transition on the next unpressed move.
            host.SendMouseMoveEvent(new MouseEvent(100, 25, CefEventFlags.None), false);
            await Expect("captures.join(',')", "gotpointercapture,lostpointercapture");
            await Expect("String(moves.includes('100/25/0'))", "true");
            host.SendMouseClickEvent(point, MouseButtonType.Left, true, 1);
            results.Add("input.capture");
            var touch = new TouchEvent
            {
                Id = 1, X = 35, Y = 25, RadiusX = 2, RadiusY = 2, Pressure = 1,
                Type = TouchEventType.Pressed, PointerType = PointerType.Touch
            };
            host.SendTouchEvent(touch);
            await Expect("touches.join(',')", "pointerdown/35/25");
            touch.Type = TouchEventType.Released;
            host.SendTouchEvent(touch);
            await Expect("touches.join(',')", "pointerdown/35/25,pointerup/35/25");
            results.Add("input.touchSequence");
            host.SendMouseWheelEvent(point, 0, -120);
            await Expect("String(wheels.includes('30/25/true') && scrollY>0)", "true");
            results.Add("input.wheel");
        }
    }
}
