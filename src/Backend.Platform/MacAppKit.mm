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

// The CEF Cocoa platform delegate does not implement ViewText. Keep source in
// memory and present it as plain text, without interpreting page markup.
static NSMutableSet<NSWindow*>* sourceWindows;

@interface CefSharpSourceWindow : NSWindow <NSWindowDelegate>
@end

@implementation CefSharpSourceWindow
- (void)windowWillClose:(NSNotification*)notification {
    [sourceWindows removeObject:self];
}
@end

extern "C" void CefSharpShowSource(const unichar* characters, int length) {
    @autoreleasepool {
        if (![NSThread isMainThread] || !NSApp || !NSScreen.mainScreen) return;
        NSRect bounds = NSMakeRect(0, 0, 780, 520);
        CefSharpSourceWindow* window = [[CefSharpSourceWindow alloc] initWithContentRect:bounds
            styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable |
                      NSWindowStyleMaskMiniaturizable | NSWindowStyleMaskResizable
            backing:NSBackingStoreBuffered defer:NO];
        window.releasedWhenClosed = NO;
        window.delegate = window;
        window.title = @"View Source";
        NSScrollView* scroll = [[NSScrollView alloc] initWithFrame:bounds];
        scroll.hasVerticalScroller = YES;
        NSTextView* text = [[NSTextView alloc] initWithFrame:NSMakeRect(0, 0, scroll.contentSize.width, bounds.size.height)];
        text.autoresizingMask = NSViewWidthSizable;
        text.verticallyResizable = YES;
        text.textContainer.widthTracksTextView = YES;
        text.richText = NO;
        text.editable = NO;
        text.selectable = YES;
        text.font = [NSFont userFixedPitchFontOfSize:12];
        text.string = [[NSString alloc] initWithCharacters:characters length:length];
        scroll.documentView = text;
        window.contentView = scroll;
        if (!sourceWindows) sourceWindows = [NSMutableSet set];
        [sourceWindows addObject:window];
        [window center];
        [window makeKeyAndOrderFront:nil];
    }
}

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
    for (NSWindow* window in sourceWindows.allObjects) [window close];
    sourceWindows = nil;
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
