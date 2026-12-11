#import <AppKit/AppKit.h>
#include "include/cef_application_mac.h"

@interface CefSharpApplication : NSApplication <CefAppProtocol>
@property(nonatomic, getter=isHandlingSendEvent) BOOL handlingSendEvent;
@end

@implementation CefSharpApplication
- (void)sendEvent:(NSEvent*)event {
    CefScopedSendingEvent scope;
    [super sendEvent:event];
}
@end

extern "C" CFRunLoopSourceRef CefSharpCreateRunLoopSource(void (*callback)(void*), void* info) {
    @autoreleasepool {
        if (![NSThread isMainThread]) {
            return nullptr;
        }
        [CefSharpApplication sharedApplication];
        if (![NSApp conformsToProtocol:@protocol(CefAppProtocol)]) {
            return nullptr;
        }
        CFRunLoopSourceContext context = {};
        context.info = info;
        context.perform = callback;
        CFRunLoopSourceRef source = CFRunLoopSourceCreate(nullptr, 0, &context);
        CFRunLoopRef loop = CFRunLoopGetMain();
        CFRunLoopAddCommonMode(loop, (__bridge CFStringRef)NSEventTrackingRunLoopMode);
        CFRunLoopAddCommonMode(loop, (__bridge CFStringRef)NSModalPanelRunLoopMode);
        CFRunLoopAddSource(loop, source, kCFRunLoopCommonModes);
        return source;
    }
}

extern "C" void CefSharpWakeRunLoop(CFRunLoopSourceRef source) {
    CFRunLoopSourceSignal(source);
    CFRunLoopWakeUp(CFRunLoopGetMain());
}

extern "C" void CefSharpReleaseRunLoopSource(CFRunLoopSourceRef source) {
    CFRunLoopSourceInvalidate(source);
    CFRelease(source);
}

extern "C" void CefSharpRunApplication() {
    @autoreleasepool {
        [NSApp run];
    }
}

extern "C" void CefSharpStopApplication() {
    [NSApp stop:nil];
    NSEvent* event = [NSEvent otherEventWithType:NSEventTypeApplicationDefined location:NSZeroPoint modifierFlags:0
                                      timestamp:0 windowNumber:0 context:nil subtype:0 data1:0 data2:0];
    [NSApp postEvent:event atStart:YES];
}

extern "C" void CefSharpRunModalMode(double seconds) {
    @autoreleasepool {
        CFRunLoopRunInMode((__bridge CFStringRef)NSModalPanelRunLoopMode, seconds, false);
    }
}
