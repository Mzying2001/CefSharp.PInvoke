using Backend.Cef;
using Backend.Cef.Interop;
using CefSharp.Enums;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace CefSharp.Core
{
    internal sealed partial class RuntimeBrowserHost
    {
        public unsafe void DragTargetDragEnter(IDragData data, MouseEvent mouseEvent, DragOperationsMask allowedOps)
        {
            if (data is not DragData payload) { throw new ArgumentException("Expected CEF drag data.", nameof(data)); }
            payload.ResetFileContents();
            payload.Use(p => Read((host, self) =>
            {
                var mouse = Mouse(mouseEvent);
                CefReference.AddRef(p);
                host->drag_target_drag_enter_fn(self, p, (nint)(&mouse), (cef_drag_operations_mask_t)allowedOps);
                return 0;
            }));
        }

        public unsafe void DragTargetDragOver(MouseEvent mouseEvent, DragOperationsMask allowedOps) => Queue((host, self) =>
        {
            var mouse = Mouse(mouseEvent);
            host->drag_target_drag_over_fn(self, (nint)(&mouse), (cef_drag_operations_mask_t)allowedOps);
        });

        public unsafe void DragTargetDragDrop(MouseEvent mouseEvent) => Queue((host, self) =>
        {
            var mouse = Mouse(mouseEvent);
            host->drag_target_drop_fn(self, (nint)(&mouse));
        });

        public unsafe void DragTargetDragLeave() => Queue((host, self) => host->drag_target_drag_leave_fn(self));
        public unsafe void DragSourceEndedAt(int x, int y, DragOperationsMask operation) =>
            Queue((host, self) => host->drag_source_ended_at_fn(self, x, y, (cef_drag_operations_mask_t)operation));
        public unsafe void DragSourceSystemDragEnded() => Queue((host, self) => host->drag_source_system_drag_ended_fn(self));
    }

    public sealed partial class ManagedCefBrowserAdapter
    {
        private unsafe nint CreateDragHandler()
        {
            if (IsDisposed || control.DragHandler == null) { return 0; }
            nint self = CefCallbackObject.Create<cef_drag_handler_t>(new Interaction(this));
            var handler = (cef_drag_handler_t*)self;
            handler->on_drag_enter = Marshal.GetFunctionPointerForDelegate(DragEnter);
            handler->on_draggable_regions_changed = Marshal.GetFunctionPointerForDelegate(RegionsChanged);
            return self;
        }

        private delegate int DragEvent(nint self, nint browser, nint data, int mask);
        private static readonly DragEvent DragEnter = (self, browser, data, mask) =>
        {
            using var payload = new DragData(data);
            return DispatchInteraction(self, browser, "drag enter", (view, target) =>
                view.DragHandler?.OnDragEnter(view, target, payload, (DragOperationsMask)mask) == true);
        };

        private delegate void RegionEvent(nint self, nint browser, nint frame, nuint count, nint regions);
        private static readonly RegionEvent RegionsChanged = OnRegionsChanged;

        private static unsafe void OnRegionsChanged(nint self, nint browser, nint frame, nuint count, nint regions)
        {
            using var source = CefReference.Take(frame);
            DispatchInteraction(self, browser, "draggable regions", (view, target) =>
            {
                using var current = new RuntimeFrame(target, CefReference.Retain(frame));
                var result = new List<DraggableRegion>(checked((int)count));
                foreach (var region in new ReadOnlySpan<cef_draggable_region_t>((void*)regions, (int)count))
                {
                    var rect = region.bounds;
                    result.Add(new DraggableRegion(rect.width, rect.height, rect.x, rect.y, region.draggable != 0));
                }
                view.DragHandler?.OnDraggableRegionsChanged(view, target, current, result);
                return false;
            });
        }
    }
}
