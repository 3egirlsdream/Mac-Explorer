#include <libproc.h>
#include <mach/mach.h>
#include <malloc/malloc.h>
#include <stdint.h>
#include <string.h>
#include <unistd.h>
#import <AppKit/AppKit.h>
#import <QuartzCore/QuartzCore.h>

extern "C" __attribute__((visibility("default")))
int64_t me_memory_footprint() {
    task_vm_info_data_t info = {};
    mach_msg_type_number_t count = TASK_VM_INFO_COUNT;
    if (task_info(mach_task_self(), TASK_VM_INFO, (task_info_t)&info, &count) != KERN_SUCCESS
        || count < TASK_VM_INFO_REV1_COUNT) return -1;
    return (int64_t)info.phys_footprint;
}

extern "C" __attribute__((visibility("default")))
void me_memory_trim_native() {
    @autoreleasepool {
        [[NSURLCache sharedURLCache] removeAllCachedResponses];
    }
    malloc_zone_pressure_relief(NULL, 0);
}

extern "C" __attribute__((visibility("default")))
int me_memory_thread_count() {
    struct proc_taskinfo info = {};
    int size = proc_pidinfo(getpid(), PROC_PIDTASKINFO, 0, &info, (int)sizeof(info));
    if (size < (int)sizeof(info) || info.pti_threadnum < 0) return -1;
    return info.pti_threadnum;
}

typedef void (*OcclusionCallback)(int occluded);

@interface MacExplorerOcclusionObserver : NSObject
@property(nonatomic, weak) NSWindow *window;
@property(nonatomic, strong) id observer;
@property(nonatomic) OcclusionCallback callback;
@end

@implementation MacExplorerOcclusionObserver
- (void)dealloc {
    if (self.observer) [NSNotificationCenter.defaultCenter removeObserver:self.observer];
}
@end

extern "C" __attribute__((visibility("default")))
int me_window_is_occluded(void *viewPointer) {
    if (!viewPointer || !NSThread.isMainThread) return -1;
    @try {
        NSView *view = (__bridge NSView *)viewPointer;
        NSWindow *window = view.window;
        if (!window) return -1;
        if (!window.isVisible || window.isMiniaturized) return 1;
        return (window.occlusionState & NSWindowOcclusionStateVisible) ? 0 : 1;
    } @catch (NSException *exception) { return -1; }
}

extern "C" __attribute__((visibility("default")))
void *me_window_occlusion_observe(void *viewPointer, OcclusionCallback callback) {
    if (!viewPointer || !callback || !NSThread.isMainThread) return nullptr;
    @try {
        NSView *view = (__bridge NSView *)viewPointer;
        NSWindow *window = view.window;
        if (!window) return nullptr;
        MacExplorerOcclusionObserver *holder = [MacExplorerOcclusionObserver new];
        holder.window = window;
        holder.callback = callback;
        __weak MacExplorerOcclusionObserver *weakHolder = holder;
        holder.observer = [NSNotificationCenter.defaultCenter addObserverForName:NSWindowDidChangeOcclusionStateNotification
            object:window queue:NSOperationQueue.mainQueue usingBlock:^(NSNotification *notification) {
                MacExplorerOcclusionObserver *current = weakHolder;
                NSWindow *target = current.window;
                if (!current.callback || !target) return;
                int occluded = (!target.isVisible || target.isMiniaturized
                    || !(target.occlusionState & NSWindowOcclusionStateVisible)) ? 1 : 0;
                current.callback(occluded);
            }];
        return (__bridge_retained void *)holder;
    } @catch (NSException *exception) { return nullptr; }
}

extern "C" __attribute__((visibility("default")))
void me_window_occlusion_unobserve(void *handle) {
    if (!handle) return;
    MacExplorerOcclusionObserver *holder = (__bridge_transfer MacExplorerOcclusionObserver *)handle;
    holder.callback = nullptr;
    if (holder.observer) {
        [NSNotificationCenter.defaultCenter removeObserver:holder.observer];
        holder.observer = nil;
    }
}

static NSArray *DiagnosticSize(NSSize size) { return @[@(size.width), @(size.height)]; }
static NSArray *DiagnosticRect(NSRect rect) {
    return @[@(rect.origin.x), @(rect.origin.y), @(rect.size.width), @(rect.size.height)];
}
static NSArray *DiagnosticTransform(CATransform3D t) {
    return @[@(t.m11), @(t.m12), @(t.m13), @(t.m14), @(t.m21), @(t.m22), @(t.m23), @(t.m24),
        @(t.m31), @(t.m32), @(t.m33), @(t.m34), @(t.m41), @(t.m42), @(t.m43), @(t.m44)];
}

// Read-only: never request a drawable, render, flush a transaction, or repair geometry here.
// A diagnostic repaint could hide the intermittent resize race we are trying to observe.
extern "C" __attribute__((visibility("default")))
int me_window_render_snapshot(void *viewPointer, uint8_t *buffer, int capacity) {
    if (!viewPointer || !buffer || capacity <= 0 || !NSThread.isMainThread) return 0;
    @autoreleasepool {
        @try {
            NSView *view = (__bridge NSView *)viewPointer;
            NSWindow *window = view.window;
            if (!window) return 0;
            CALayer *layer = view.layer;
            CALayer *presentation = layer.presentationLayer;
            CAMetalLayer *metal = [layer isKindOfClass:CAMetalLayer.class] ? (CAMetalLayer *)layer : nil;
            NSDictionary *snapshot = @{
                @"windowNumber": @(window.windowNumber),
                @"windowFrame": DiagnosticRect(window.frame),
                @"windowScale": @(window.backingScaleFactor),
                @"screenScale": @(window.screen.backingScaleFactor),
                @"screenNumber": window.screen.deviceDescription[@"NSScreenNumber"] ?: NSNull.null,
                @"screenFrame": DiagnosticRect(window.screen.frame),
                @"contentSize": DiagnosticSize(window.contentView.bounds.size),
                @"viewSize": DiagnosticSize(view.frame.size),
                @"viewBoundsSize": DiagnosticSize(view.bounds.size),
                @"backingSize": DiagnosticSize([view convertSizeToBacking:view.bounds.size]),
                @"visible": @(window.isVisible), @"miniaturized": @(window.isMiniaturized),
                @"occluded": @(!(window.occlusionState & NSWindowOcclusionStateVisible)),
                @"zoomed": @(window.isZoomed), @"liveResize": @(view.inLiveResize),
                @"styleMask": @(window.styleMask),
                @"layerKind": metal ? @"Metal" : layer ? @"CALayer" : @"none",
                @"layerSize": DiagnosticSize(layer.bounds.size),
                @"contentsScale": @(layer.contentsScale),
                @"contentsGravity": layer.contentsGravity ?: NSNull.null,
                @"contentsRect": DiagnosticRect(layer.contentsRect),
                @"layerTransform": layer ? DiagnosticTransform(layer.transform) : NSNull.null,
                @"sublayerTransform": layer ? DiagnosticTransform(layer.sublayerTransform) : NSNull.null,
                @"animationCount": @(layer.animationKeys.count),
                @"backgroundAlpha": @(layer.backgroundColor ? CGColorGetAlpha(layer.backgroundColor) : 0),
                @"cornerRadius": @(layer.cornerRadius),
                @"presentationBounds": presentation ? DiagnosticRect(presentation.bounds) : NSNull.null,
                @"presentationTransform": presentation ? DiagnosticTransform(presentation.transform) : NSNull.null,
                @"drawableSize": metal ? DiagnosticSize(metal.drawableSize) : NSNull.null,
                @"presentsWithTransaction": metal ? @(metal.presentsWithTransaction) : NSNull.null
            };
            NSData *json = [NSJSONSerialization dataWithJSONObject:snapshot options:0 error:nil];
            if (!json || json.length > (NSUInteger)capacity) return -1;
            memcpy(buffer, json.bytes, json.length);
            return (int)json.length;
        } @catch (NSException *exception) { return -1; }
    }
}
