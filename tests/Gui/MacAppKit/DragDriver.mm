#import <AppKit/AppKit.h>
#import <CoreGraphics/CoreGraphics.h>

static double uptime() {
    return NSProcessInfo.processInfo.systemUptime;
}

static void post(CGEventType type, CGPoint point, NSMutableArray* events) {
    CGEventRef event = CGEventCreateMouseEvent(nullptr, type, point, kCGMouseButtonLeft);
    if (!event) [NSException raise:@"MouseEvent" format:@"Cannot create event %u", type];
    CGEventSetIntegerValueField(event, kCGMouseEventClickState, 1);
    [events addObject:@{@"time": @(uptime()), @"type": @(type), @"x": @(point.x), @"y": @(point.y)}];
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
    [task waitUntilExit];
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
        images[@"before"] = capture(window, @"before.png");
        post(kCGEventMouseMoved, point, events);
        [NSThread sleepForTimeInterval:0.15];
        if (!ownsWindow(pid, window, point) || CGEventSourceButtonState(kCGEventSourceStateCombinedSessionState, kCGMouseButtonLeft)) return 4;
        @try {
            post(kCGEventLeftMouseDown, point, events);
            for (int step = 1; step <= 100; ++step) {
                [NSThread sleepForTimeInterval:0.02];
                point.x += 1.2;
                post(kCGEventLeftMouseDragged, point, events);
                if (step == 50) images[@"dragging"] = capture(window, @"dragging.png");
            }
        } @finally {
            post(kCGEventLeftMouseUp, point, events);
        }
        [NSThread sleepForTimeInterval:0.2];
        images[@"after"] = capture(window, @"after.png");
        NSDictionary* report = @{
            @"desktopSession": @(desktop), @"inputSource": @"coregraphics", @"pid": @(pid),
            @"window": window, @"events": events, @"screenshots": images
        };
        NSData* json = [NSJSONSerialization dataWithJSONObject:report options:NSJSONWritingPrettyPrinted error:nil];
        return [json writeToFile:@"automation.json" atomically:YES] ? 0 : 5;
    }
}
