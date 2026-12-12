#import <AppKit/AppKit.h>
#import <CoreGraphics/CoreGraphics.h>

static NSWindow* window;
static NSPoint initial;
static NSUInteger moves;
static NSPoint lastOrigin;
static id observer;
static id mouseMonitor;

extern "C" void RunEventTrackingMode() {
    @autoreleasepool {
        CFRunLoopRunInMode((__bridge CFStringRef)NSEventTrackingRunLoopMode, 0.6, false);
    }
}

extern "C" int ShowDragWindow() {
    @autoreleasepool {
        if (![NSThread isMainThread] || ![NSScreen mainScreen]) return 0;
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        window = [[NSWindow alloc] initWithContentRect:NSMakeRect(0, 0, 520, 160)
                                            styleMask:NSWindowStyleMaskTitled
                                              backing:NSBackingStoreBuffered defer:NO];
        window.releasedWhenClosed = NO;
        window.title = @"Drag this window slowly for at least two seconds";
        [window center];
        [window makeKeyAndOrderFront:nil];
        [NSApp activateIgnoringOtherApps:YES];
        initial = lastOrigin = window.frame.origin;
        moves = 0;
        observer = [[NSNotificationCenter defaultCenter] addObserverForName:NSWindowDidMoveNotification
            object:window queue:nil usingBlock:^(NSNotification* note) {
                if (([NSEvent pressedMouseButtons] & 1) && !NSEqualPoints(window.frame.origin, lastOrigin)) {
                    lastOrigin = window.frame.origin;
                    ++moves;
                }
            }];
        return window != nil;
    }
}

extern "C" int PublishDragWindow(const char* path) {
    @autoreleasepool {
        if (!NSApp.active || !window.keyWindow || !(window.occlusionState & NSWindowOcclusionStateVisible)) return 0;
        window.title = @"Checking renderer responsiveness during an automated drag";
        NSString* ready = [[[NSString stringWithUTF8String:path] stringByDeletingLastPathComponent]
            stringByAppendingPathComponent:@"pointer.json"];
        __block double pressed = 0;
        window.acceptsMouseMovedEvents = YES;
        mouseMonitor = [NSEvent addLocalMonitorForEventsMatchingMask:NSEventMaskLeftMouseDown | NSEventMaskLeftMouseUp | NSEventMaskMouseMoved
            handler:^NSEvent*(NSEvent* event) {
                NSLog(@"[DEBUG-drag] type=%lu target=%d location=%@", event.type, event.window == window, NSStringFromPoint(event.locationInWindow));
                if (event.type == NSEventTypeMouseMoved) return event;
                if (event.window == window && NSPointInRect(event.locationInWindow, window.contentView.bounds)) {
                    if (event.type == NSEventTypeLeftMouseDown) {
                        pressed = NSProcessInfo.processInfo.systemUptime;
                    } else if (pressed > 0) {
                        NSDictionary* confirmation = @{
                            @"window": @(event.windowNumber), @"pressed": @(pressed),
                            @"released": @(NSProcessInfo.processInfo.systemUptime)
                        };
                        NSData* json = [NSJSONSerialization dataWithJSONObject:confirmation options:0 error:nil];
                        [json writeToFile:ready atomically:YES];
                        [NSEvent removeMonitor:mouseMonitor];
                        mouseMonitor = nil;
                    }
                }
                return event;
            }];
        NSRect frame = window.frame;
        double titleHeight = NSHeight(frame) - NSHeight([window contentRectForFrameRect:frame]);
        double top = NSMaxY(NSScreen.screens.firstObject.frame) - NSMaxY(frame);
        NSDictionary* info = @{
            @"pid": @(NSProcessInfo.processInfo.processIdentifier), @"window": @(window.windowNumber),
            @"x": @(NSMidX(frame)), @"y": @(top + titleHeight / 2),
            @"scale": @(window.backingScaleFactor), @"screen": window.screen.localizedName
        };
        NSData* json = [NSJSONSerialization dataWithJSONObject:info options:0 error:nil];
        return [json writeToFile:[NSString stringWithUTF8String:path] atomically:YES] ? 1 : -1;
    }
}

extern "C" int ReadDragWindow(double* dx, double* dy, double* scale, int* pressed, double* time) {
    @autoreleasepool {
        *time = NSProcessInfo.processInfo.systemUptime;
        *dx = window.frame.origin.x - initial.x;
        *dy = window.frame.origin.y - initial.y;
        *scale = window.backingScaleFactor;
        *pressed = ([NSEvent pressedMouseButtons] & 1) != 0;
        return (int)moves;
    }
}

extern "C" void CloseDragWindow() {
    @autoreleasepool {
        if (mouseMonitor) {
            [NSEvent removeMonitor:mouseMonitor];
            mouseMonitor = nil;
        }
        [[NSNotificationCenter defaultCenter] removeObserver:observer];
        observer = nil;
        [window close];
        window = nil;
    }
}
