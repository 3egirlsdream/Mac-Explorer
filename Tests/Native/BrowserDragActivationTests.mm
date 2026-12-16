#import "../../Platforms/MacOS/FileDeliveryStatusItem.mm"
#import "../../Platforms/MacOS/NativeFileDrag.mm"
#import "../../Platforms/MacOS/WindowShadow.mm"
#include <cassert>
#include <cmath>
#include <cstdio>

@interface MEBrowserTestApplication : NSApplication
@property(nonatomic) NSUInteger orderingPreventions;
@property(nonatomic) BOOL simulatedActive;
@end
@implementation MEBrowserTestApplication
- (BOOL)isActive { return self.simulatedActive; }
- (void)preventWindowOrdering { self.orderingPreventions++; }
@end

@interface MEBrowserTestWindow : NSWindow
@property(nonatomic) BOOL simulatedKeyWindow;
@end
@implementation MEBrowserTestWindow
- (BOOL)isKeyWindow { return self.simulatedKeyWindow; }
@end

@interface MEBrowserTestView : NSView
@property(nonatomic) NSUInteger downs;
@property(nonatomic) NSUInteger drags;
@property(nonatomic) NSUInteger ups;
@property(nonatomic) BOOL protectedBeforeDispatch;
@property(nonatomic) BOOL pumpMouseUpDuringDrag;
@property(nonatomic) NSUInteger previousPreventions;
@end
@implementation MEBrowserTestView
- (BOOL)isFlipped { return YES; }
- (void)mouseDown:(NSEvent *)event { self.downs++; }
- (void)mouseDragged:(NSEvent *)event {
    self.protectedBeforeDispatch = ((MEBrowserTestApplication *)NSApp).orderingPreventions > self.previousPreventions;
    self.drags++;
    if (self.pumpMouseUpDuringDrag)
        [self mouseUp:event];
}
- (void)mouseUp:(NSEvent *)event { self.ups++; }
@end

static int gCallbackCalls = 0;
static double gLastX = -1;
static double gLastY = -1;
static int gAllowDelay = 0;

static int TestCanDelayCallback(void *nsView, double x, double y) {
    (void)nsView;
    gCallbackCalls++;
    gLastX = x;
    gLastY = y;
    return gAllowDelay;
}

int main() {
    @autoreleasepool {
        MEBrowserTestApplication *app = [MEBrowserTestApplication sharedApplication];
        [app setActivationPolicy:NSApplicationActivationPolicyProhibited];

        MEBrowserTestWindow *window = [[MEBrowserTestWindow alloc]
            initWithContentRect:NSMakeRect(100, 100, 600, 400)
            styleMask:NSWindowStyleMaskBorderless
            backing:NSBackingStoreBuffered
            defer:NO];
        window.releasedWhenClosed = NO;

        MEBrowserTestView *view = [[MEBrowserTestView alloc] initWithFrame:NSMakeRect(0, 0, 600, 400)];
        window.contentView = view;

        // Install before KVO creates its notifying subclass, then prepare chrome.
        MacExplorerPrepareBrowserDrag((__bridge void *)view, TestCanDelayCallback);
        view.wantsLayer = YES;
        me_window_chrome_prepare((__bridge void *)view);
        Class observedClass = object_getClass(view);

        // Idempotent re-prepare keeps KVO intact and does not replace the class.
        MacExplorerPrepareBrowserDrag((__bridge void *)view, TestCanDelayCallback);
        assert(object_getClass(view) == observedClass);
        assert([view class] != Nil && view.observationInfo != NULL);
        view.layer = [CAMetalLayer new];
        assert([view.layer.contentsGravity isEqualToString:kCAGravityBottomLeft]
            || [view.layer.contentsGravity isEqualToString:kCAGravityTopLeft]);

        // 1. Background click on a draggable file delays ordering and converts flipped coordinates.
        gAllowDelay = 1;
        gCallbackCalls = 0;
        NSEvent *downFile = [NSEvent mouseEventWithType:NSEventTypeLeftMouseDown
            location:NSMakePoint(120, 320) modifierFlags:0 timestamp:1
            windowNumber:window.windowNumber context:nil eventNumber:10 clickCount:1 pressure:1];
        assert([view shouldDelayWindowOrderingForEvent:downFile]);
        assert(gCallbackCalls == 1);
        assert(fabs(gLastX - 120.0) < 0.01);
        assert(fabs(gLastY - 80.0) < 0.01); // 400 - 320 on flipped view

        // Small jitter (< 5pt) does NOT prevent ordering so a plain click still activates on mouse-up.
        [view mouseDown:downFile];
        view.previousPreventions = app.orderingPreventions;
        NSEvent *jitter = [NSEvent mouseEventWithType:NSEventTypeLeftMouseDragged
            location:NSMakePoint(123, 318) modifierFlags:0 timestamp:2
            windowNumber:window.windowNumber context:nil eventNumber:10 clickCount:1 pressure:1];
        [view mouseDragged:jitter];
        assert(!view.protectedBeforeDispatch);
        assert(app.orderingPreventions == 0);
        NSEvent *up = [NSEvent mouseEventWithType:NSEventTypeLeftMouseUp
            location:NSMakePoint(123, 318) modifierFlags:0 timestamp:3
            windowNumber:window.windowNumber context:nil eventNumber:10 clickCount:1 pressure:1];
        [view mouseUp:up];
        assert(app.orderingPreventions == 0);

        // 2. Dragging >= 5pt prevents window ordering BEFORE Avalonia's mouseDragged handler runs.
        assert([view shouldDelayWindowOrderingForEvent:downFile]);
        [view mouseDown:downFile];
        view.pumpMouseUpDuringDrag = YES;
        view.previousPreventions = app.orderingPreventions;
        NSEvent *dragFile = [NSEvent mouseEventWithType:NSEventTypeLeftMouseDragged
            location:NSMakePoint(126, 320) modifierFlags:0 timestamp:4
            windowNumber:window.windowNumber context:nil eventNumber:10 clickCount:1 pressure:1];
        [view mouseDragged:dragFile];
        assert(view.protectedBeforeDispatch);
        assert(app.orderingPreventions == 1);
        view.pumpMouseUpDuringDrag = NO;

        // 3. Another window of the same active app is key (self.window is not key): still delays ordering.
        app.simulatedActive = YES;
        window.simulatedKeyWindow = NO;
        assert([view shouldDelayWindowOrderingForEvent:downFile]);
        [view mouseDown:downFile];
        MacExplorerBrowserPrepareDrag(view);
        assert(app.orderingPreventions == 2);

        // 4. Active key window does not delay ordering or invoke hit-test callback.
        window.simulatedKeyWindow = YES;
        int callsBeforeActive = gCallbackCalls;
        assert(![view shouldDelayWindowOrderingForEvent:downFile]);
        assert(gCallbackCalls == callsBeforeActive);
        app.simulatedActive = NO;
        window.simulatedKeyWindow = NO;

        // 5. Non-draggable region (title bar / empty space / button) does not delay or prevent ordering.
        gAllowDelay = 0;
        NSEvent *downBlank = [NSEvent mouseEventWithType:NSEventTypeLeftMouseDown
            location:NSMakePoint(10, 390) modifierFlags:0 timestamp:5
            windowNumber:window.windowNumber context:nil eventNumber:11 clickCount:1 pressure:1];
        assert(![view shouldDelayWindowOrderingForEvent:downBlank]);
        [view mouseDown:downBlank];
        NSEvent *dragBlank = [NSEvent mouseEventWithType:NSEventTypeLeftMouseDragged
            location:NSMakePoint(40, 390) modifierFlags:0 timestamp:6
            windowNumber:window.windowNumber context:nil eventNumber:11 clickCount:1 pressure:1];
        view.previousPreventions = app.orderingPreventions;
        [view mouseDragged:dragBlank];
        assert(!view.protectedBeforeDispatch);
        assert(app.orderingPreventions == 2);
        [view mouseUp:dragBlank];

        // 6. Double-click and right-click never delay ordering.
        gAllowDelay = 1;
        NSEvent *doubleClick = [NSEvent mouseEventWithType:NSEventTypeLeftMouseDown
            location:NSMakePoint(120, 320) modifierFlags:0 timestamp:7
            windowNumber:window.windowNumber context:nil eventNumber:12 clickCount:2 pressure:1];
        assert(![view shouldDelayWindowOrderingForEvent:doubleClick]);
        NSEvent *rightClick = [NSEvent mouseEventWithType:NSEventTypeRightMouseDown
            location:NSMakePoint(120, 320) modifierFlags:0 timestamp:8
            windowNumber:window.windowNumber context:nil eventNumber:13 clickCount:1 pressure:1];
        assert(![view shouldDelayWindowOrderingForEvent:rightClick]);

        // 7. Detaching clears the callback cleanly.
        MacExplorerDetachBrowserDrag((__bridge void *)view);
        int callsBeforeDetached = gCallbackCalls;
        assert(![view shouldDelayWindowOrderingForEvent:downFile]);
        assert(gCallbackCalls == callsBeforeDetached);

        [window close];
        puts("Browser drag activation native checks passed");
    }
    return 0;
}
