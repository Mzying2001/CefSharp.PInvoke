#import <AppKit/AppKit.h>
#import <CoreGraphics/CoreGraphics.h>
#include <initializer_list>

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

extern "C" int ShowDragWindow(int automated) {
    @autoreleasepool {
        if (![NSThread isMainThread] || ![NSScreen mainScreen]) return 0;
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        // Keep the automated gesture clear of notification panels at the center of the desktop.
        NSRect visible = NSScreen.mainScreen.visibleFrame;
        NSRect content = NSMakeRect(NSMinX(visible) + 24, NSMinY(visible) + 32, 520, 160);
        window = [[NSWindow alloc] initWithContentRect:content
                                            styleMask:NSWindowStyleMaskTitled
                                              backing:NSBackingStoreBuffered defer:NO];
        window.releasedWhenClosed = NO;
        window.title = @"Drag this window slowly for at least two seconds";
        if (!automated) [window center];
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
        NSRect frame = window.frame;
        double titleHeight = NSHeight(frame) - NSHeight([window contentRectForFrameRect:frame]);
        NSPoint title = NSMakePoint(NSMinX(frame) + 90, NSMaxY(frame) - titleHeight / 2);
        for (double offset : {0.0, 60.0}) {
            NSPoint point = NSMakePoint(title.x, title.y - offset);
            NSInteger hit = [NSWindow windowNumberAtPoint:point belowWindowWithWindowNumber:0];
            if (hit != window.windowNumber) {
                NSLog(@"AppKit point %@ hits %ld instead of %ld", NSStringFromPoint(point), (long)hit, (long)window.windowNumber);
                return 0;
            }
        }
        window.title = @"Checking renderer responsiveness during an automated drag";
        NSString* ready = [[[NSString stringWithUTF8String:path] stringByDeletingLastPathComponent]
            stringByAppendingPathComponent:@"pointer.json"];
        __block double pressed = 0;
        mouseMonitor = [NSEvent addLocalMonitorForEventsMatchingMask:NSEventMaskLeftMouseDown | NSEventMaskLeftMouseUp
            handler:^NSEvent*(NSEvent* event) {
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
        double top = NSMaxY(NSScreen.screens.firstObject.frame) - title.y;
        NSDictionary* info = @{
            @"pid": @(NSProcessInfo.processInfo.processIdentifier), @"window": @(window.windowNumber),
            @"x": @(title.x), @"y": @(top),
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
