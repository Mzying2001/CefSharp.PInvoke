#import <AppKit/AppKit.h>
#import <CoreGraphics/CoreGraphics.h>

static double uptime() {
    return NSProcessInfo.processInfo.systemUptime;
}

static void post(CGEventType type, CGPoint point, NSMutableArray* events) {
    CGEventRef event = CGEventCreateMouseEvent(nullptr, type, point, kCGMouseButtonLeft);
    if (!event) [NSException raise:@"MouseEvent" format:@"Cannot create event %u", type];
    // The WindowServer needs relative movement as well as the absolute cursor path.
    if (type == kCGEventLeftMouseDragged) {
        CGEventSetIntegerValueField(event, kCGMouseEventDeltaX, point.x - [events.lastObject[@"x"] doubleValue]);
    }
    CGEventSetIntegerValueField(event, kCGMouseEventClickState, 1);
    if (type == kCGEventLeftMouseDown) {
        CGEventSetIntegerValueField(event, kCGMouseEventNumber, CGEventSourceCounterForEventType(
            kCGEventSourceStateCombinedSessionState, kCGEventLeftMouseDown) + 1);
    }
    if (type == kCGEventLeftMouseDragged || type == kCGEventLeftMouseUp) {
        CGEventSetIntegerValueField(event, kCGMouseEventNumber, [events.lastObject[@"number"] longLongValue]);
    }
    [events addObject:@{@"time": @(uptime()), @"type": @(type),
                        @"number": @(CGEventGetIntegerValueField(event, kCGMouseEventNumber)),
                        @"deltaX": @(CGEventGetIntegerValueField(event, kCGMouseEventDeltaX)), @"x": @(point.x), @"y": @(point.y)}];
    CGEventPost(kCGHIDEventTap, event);
    CFRelease(event);
}

static NSString* capture(NSNumber* window, NSString* name) {
    if (!CGPreflightScreenCaptureAccess()) return @"Screen capture permission unavailable";
    NSTask* task = [NSTask new];
    task.executableURL = [NSURL fileURLWithPath:@"/usr/sbin/screencapture"];
    task.arguments = @[@"-x", @"-o", @"-l", window.stringValue, name];
    NSError* error = nil;
    if (![task launchAndReturnError:&error]) return error.localizedDescription;
    double deadline = uptime() + 2;
    while (task.running && uptime() < deadline) [NSThread sleepForTimeInterval:0.01];
    if (task.running) {
        [task terminate];
        return @"screencapture timed out";
    }
    return task.terminationStatus == 0 ? @"captured" : @"screencapture failed";
}

static BOOL ownsWindow(pid_t pid, NSNumber* window, CGPoint point) {
    if (NSWorkspace.sharedWorkspace.frontmostApplication.processIdentifier != pid) return NO;
    NSArray* list = CFBridgingRelease(CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly, kCGNullWindowID));
    for (NSDictionary* item in list) {
        CGRect bounds;
        if (!CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)item[(__bridge id)kCGWindowBounds], &bounds) ||
            !CGRectContainsPoint(bounds, point) || [item[(__bridge id)kCGWindowLayer] intValue] != 0) continue;
        return [item[(__bridge id)kCGWindowOwnerPID] intValue] == pid && [item[(__bridge id)kCGWindowNumber] isEqual:window];
    }
    return NO;
}

int main(int argc, char** argv) {
    @autoreleasepool {
        if (argc != 2) return 2;
        pid_t pid = atoi(argv[1]);
        NSDictionary* info = [NSJSONSerialization JSONObjectWithData:[NSData dataWithContentsOfFile:@"window.json"]
                                                             options:0 error:nil];
        NSNumber* window = info[@"window"];
        CGPoint point = CGPointMake([info[@"x"] doubleValue], [info[@"y"] doubleValue]);
        NSDictionary* session = CFBridgingRelease(CGSessionCopyCurrentDictionary());
        BOOL desktop = [session[(__bridge id)kCGSessionOnConsoleKey] boolValue] &&
                       [session[(__bridge id)kCGSessionLoginDoneKey] boolValue] && CGMainDisplayID() != kCGNullDirectDisplay;
        BOOL allowed = CGPreflightPostEventAccess();
        NSLog(@"desktop=%d post=%d screenCapture=%d window=%@", desktop, allowed, CGPreflightScreenCaptureAccess(), info);
        if (!desktop || !allowed || pid <= 0 || [info[@"pid"] intValue] != pid || !ownsWindow(pid, window, point)) return 3;

        NSMutableArray* events = [NSMutableArray array];
        NSMutableDictionary* images = [NSMutableDictionary dictionary];
        // Hover alone does not prove that a freshly activated application receives button events.
        if (getenv("CAPTURE")) capture(window, @"window.png");
        if (getenv("FOCUS")) {
            [NSApplication sharedApplication];
            [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
            [NSApp activateIgnoringOtherApps:YES];
            [NSThread sleepForTimeInterval:0.5];
            [[NSRunningApplication runningApplicationWithProcessIdentifier:pid] activateWithOptions:0];
            [NSThread sleepForTimeInterval:1.0];
        }
        double started = uptime();
        NSMutableArray* focus = [NSMutableArray array];
        CGPoint interior = CGPointMake(point.x, point.y + 60);
        while (![[NSFileManager defaultManager] fileExistsAtPath:@"pointer.json"]) {
            if (uptime() - started > 5) {
                NSLog(@"AppKit did not receive a click in the probe content");
                return 6;
            }
            if (!ownsWindow(pid, window, interior)) return 4;
            if (getenv("WARP")) CGWarpMouseCursorPosition(interior);
            if (getenv("JOG")) post(kCGEventMouseMoved, CGPointMake(interior.x - 90, interior.y + 20), focus);
            post(kCGEventMouseMoved, interior, focus);
            [NSThread sleepForTimeInterval:0.1];
            if (!ownsWindow(pid, window, interior) || CGEventSourceButtonState(kCGEventSourceStateCombinedSessionState, kCGMouseButtonLeft)) return 4;
            @try {
                post(kCGEventLeftMouseDown, interior, focus);
                [NSThread sleepForTimeInterval:0.1];
            } @finally {
                post(kCGEventLeftMouseUp, interior, focus);
            }
            if (focus.count <= 4) {
                NSTask* task = [NSTask new];
                task.executableURL = [NSURL fileURLWithPath:@"/usr/sbin/screencapture"];
                task.arguments = @[@"-x", @"-m", @"-C", @"-R200,120,624,316", @"area.png"];
                if ([task launchAndReturnError:nil]) [task waitUntilExit];
                NSArray* list = CFBridgingRelease(CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly, kCGNullWindowID));
                for (NSDictionary* item in list) {
                    CGRect bounds;
                    if (CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)item[(__bridge id)kCGWindowBounds], &bounds) &&
                        CGRectContainsPoint(bounds, interior)) NSLog(@"[DEBUG-drag] owner=%@ id=%@ level=%@",
                        item[(__bridge id)kCGWindowOwnerName], item[(__bridge id)kCGWindowNumber], item[(__bridge id)kCGWindowLayer]);
                }
            }
            [NSThread sleepForTimeInterval:0.8];
        }
        NSLog(@"AppKit confirmed a click after %.2f seconds", uptime() - started);
        if (!ownsWindow(pid, window, point)) return 4;
        images[@"before"] = capture(window, @"before.png");
        if (getenv("WARP")) CGWarpMouseCursorPosition(point);
        post(kCGEventMouseMoved, point, events);
        [NSThread sleepForTimeInterval:0.15];
        if (!ownsWindow(pid, window, point) || CGEventSourceButtonState(kCGEventSourceStateCombinedSessionState, kCGMouseButtonLeft)) return 4;
        @try {
            post(kCGEventLeftMouseDown, point, events);
            double start = uptime();
            for (int step = 1; step <= 40; ++step) {
                double delay = start + step * 0.06 - uptime();
                if (delay > 0) [NSThread sleepForTimeInterval:delay];
                point.x += 3;
                post(kCGEventLeftMouseDragged, point, events);
                if (step == 20) images[@"dragging"] = capture(window, @"dragging.png");
            }
        } @finally {
            post(kCGEventLeftMouseUp, point, events);
        }
        [NSThread sleepForTimeInterval:0.2];
        images[@"after"] = capture(window, @"after.png");
        NSDictionary* report = @{
            @"desktopSession": @(desktop), @"inputSource": @"coregraphics", @"pid": @(pid),
            @"window": window, @"focus": focus, @"events": events, @"screenshots": images
        };
        NSData* json = [NSJSONSerialization dataWithJSONObject:report options:NSJSONWritingPrettyPrinted error:nil];
        return [json writeToFile:@"automation.json" atomically:YES] ? 0 : 5;
    }
}
