#import <AppKit/AppKit.h>
#include <atomic>

// Runs only in the source fixture. Inspect this process's new AppKit windows in modal mode.
static std::atomic<int> state{0};

static NSButton* CancelButton(NSView* view) {
    if ([view isKindOfClass:[NSButton class]]) {
        NSButton* button = (NSButton*)view;
        if (button.enabled && ![button isHiddenOrHasHiddenAncestor] &&
            ([button.keyEquivalent isEqualToString:@"\033"] || [button.title isEqualToString:@"Cancel"])) {
            return button;
        }
    }
    for (NSView* child in view.subviews) {
        if (NSButton* button = CancelButton(child)) return button;
    }
    return nil;
}

extern "C" int WatchPrintPanel() {
    if (![NSThread isMainThread] || NSApp.modalWindow) return 0;
    NSSet* existing = [NSSet setWithArray:NSApp.windows];
    state = 0;
    __block int polls = 0;
    NSTimer* timer = [NSTimer timerWithTimeInterval:0.05 repeats:YES block:^(NSTimer* timer) {
        for (NSWindow* window in NSApp.windows) {
            if (!window.visible || [existing containsObject:window]) continue;
            if (polls == 10) NSLog(@"Print fixture window %@", window.className);
            if (![window.className containsString:@"Print"] && ![window.title isEqualToString:@"Print"] &&
                !(NSPrintOperation.currentOperation && NSApp.modalWindow == window)) continue;
            if (NSButton* cancel = CancelButton(window.contentView)) {
                [timer invalidate];
                [cancel performClick:nil];
                dispatch_async(dispatch_get_main_queue(), ^{ state = window.visible ? -1 : 1; });
                return;
            }
        }
        if (++polls >= 120) {
            [timer invalidate];
            state = -1;
        }
    }];
    [NSRunLoop.mainRunLoop addTimer:timer forMode:NSRunLoopCommonModes];
    [NSRunLoop.mainRunLoop addTimer:timer forMode:NSModalPanelRunLoopMode];
    return 1;
}

extern "C" int PrintPanelState() {
    return state.load();
}
