#include "TrackingProbe.mm"
int main() {
    @autoreleasepool {
        [NSApplication sharedApplication];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        [NSApp finishLaunching];
        ShowDragWindow();
        [NSEvent addLocalMonitorForEventsMatchingMask:(NSEventMaskLeftMouseDown | NSEventMaskLeftMouseUp | NSEventMaskLeftMouseDragged) handler:^NSEvent*(NSEvent* e) {
            if (e.type != NSEventTypeLeftMouseDragged || e.locationInWindow.x < 268)
                NSLog(@"[DEBUG-drag] event=%@ target=%d title=%@", e, e.window == window, NSStringFromRect(window.frame));
            return e;
        }];
        [[NSNotificationCenter defaultCenter] addObserverForName:NSWindowWillMoveNotification object:window queue:nil usingBlock:^(NSNotification* n) {
            NSLog(@"[DEBUG-drag] will move");
        }];
        [NSTimer scheduledTimerWithTimeInterval:0.15 repeats:YES block:^(NSTimer* t) {
            if (![[NSFileManager defaultManager] fileExistsAtPath:@"window.json"]) PublishDragWindow("window.json");
            if ([[NSFileManager defaultManager] fileExistsAtPath:@"automation.json"]) {
                NSLog(@"[DEBUG-drag] result moves=%lu frame=%@ starting=%@", moves, NSStringFromRect(window.frame), NSStringFromPoint(initial));
                [NSApp stop:nil];
            }
        }];
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{ exit(2); });
        [NSApp run];
    }
}
