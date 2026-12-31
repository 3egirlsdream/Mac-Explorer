#import <AppKit/AppKit.h>
#import <Quartz/Quartz.h>
#import "DocumentPreviewScrollbars.h"

// Owned by NativeControlHost; all calls and callbacks run on the AppKit main thread.
typedef void (*DocumentKeyCallback)(unsigned short key);
@interface MEDocumentPreview : NSView
@property(nonatomic, strong) PDFView *pdf;
@property(nonatomic, strong) QLPreviewView *quickLook;
@property(nonatomic, strong) id keyMonitor;
@property(nonatomic) DocumentKeyCallback callback;
@property(nonatomic) BOOL navigationKeys;
@property(nonatomic) BOOL occluded;
@property(nonatomic) BOOL hostHidden;
@property(nonatomic) CGFloat documentWidth;
@property(nonatomic, strong) MEDocumentScrollStyle *scrollStyle;
- (void)clearDocument;
- (void)fitWidth;
- (void)applyOcclusion;
@end
@implementation MEDocumentPreview
- (void)setHidden:(BOOL)hidden {
    self.hostHidden = hidden;
    [super setHidden:(hidden || self.occluded)];
}
- (NSView *)hitTest:(NSPoint)point {
    if (self.occluded || self.hidden) return nil;
    return [super hitTest:point];
}
- (void)applyOcclusion {
    BOOL occluded = self.occluded;
    if (occluded) {
        NSWindow *window = self.window;
        NSResponder *responder = window.firstResponder;
        if (window && [responder isKindOfClass:NSView.class] && [(NSView *)responder isDescendantOf:self]) {
            NSView *target = (self.superview && self.superview.window == window)
                ? self.superview
                : window.contentView;
            if (target && target != self && ![target isDescendantOf:self])
                [window makeFirstResponder:target];
        }
    }
    self.pdf.hidden = occluded;
    self.quickLook.hidden = occluded;
    [super setHidden:(self.hostHidden || occluded)];
}
- (void)fitWidth {
    if (!self.pdf.document || self.bounds.size.width <= 16) return;
    if (self.documentWidth > 0)
        self.pdf.scaleFactor = MAX(0.01, (self.bounds.size.width - 16) / self.documentWidth);
}
- (void)setFrameSize:(NSSize)size {
    BOOL changedWidth = fabs(size.width - self.frame.size.width) > 0.5;
    PDFDestination *position = self.pdf.currentDestination;
    [super setFrameSize:size];
    self.pdf.frame = self.bounds;
    self.quickLook.frame = self.bounds;
    if (changedWidth) {
        [self fitWidth];
        if (position) [self.pdf goToDestination:position];
    }
}
- (void)clearDocument {
    [self.scrollStyle clear];
    NSResponder *responder = self.window.firstResponder;
    if ([responder isKindOfClass:NSView.class] && [(NSView *)responder isDescendantOf:self])
        [self.window makeFirstResponder:self.window.contentView];
    self.documentWidth = 0;
    self.pdf.document = nil;
    [self.pdf removeFromSuperview]; self.pdf = nil;
    self.quickLook.previewItem = nil;
    [self.quickLook close];
    [self.quickLook removeFromSuperview]; self.quickLook = nil;
}
- (void)dealloc {
    if (_keyMonitor) {
        [NSEvent removeMonitor:_keyMonitor];
        _keyMonitor = nil;
    }
}
@end

extern "C" {
void *me_document_preview_create(DocumentKeyCallback callback, bool navigationKeys) {
    MEDocumentPreview *view = [[MEDocumentPreview alloc] initWithFrame:NSMakeRect(0, 0, 640, 480)];
    view.wantsLayer = YES;
    view.layer.masksToBounds = YES;
    view.callback = callback;
    view.navigationKeys = navigationKeys;
    view.scrollStyle = [MEDocumentScrollStyle new];
    __weak MEDocumentPreview *weakView = view;
    view.keyMonitor = [NSEvent addLocalMonitorForEventsMatchingMask:NSEventMaskKeyDown handler:^NSEvent *(NSEvent *event) {
        MEDocumentPreview *current = weakView;
        if (!current || current.occluded || current.hiddenOrHasHiddenAncestor || !current.callback || event.window != current.window) return event;
        NSResponder *responder = current.window.firstResponder;
        if (![responder isKindOfClass:NSView.class] || ![(NSView *)responder isDescendantOf:current]) return event;
        NSEventModifierFlags modifiers = event.modifierFlags & (NSEventModifierFlagCommand | NSEventModifierFlagControl | NSEventModifierFlagOption | NSEventModifierFlagShift);
        if (modifiers != 0) return event;
        unsigned short key = event.keyCode;
        if (key == 53 || key == 36 || key == 76 || (current.navigationKeys && (key == 49 || key == 51))) {
            current.callback(key);
            return nil;
        }
        return event;
    }];
    return (__bridge_retained void *)view;
}
// 0: unreadable, 1: loaded (Quick Look completes asynchronously), 2: locked PDF.
void me_document_preview_navigate(void *handle, int number, const char *text) {
    MEDocumentPreview *view = (__bridge MEDocumentPreview *)handle;
    if (!view.pdf.document || number < 1 || number > view.pdf.document.pageCount) return;
    PDFPage *page = [view.pdf.document pageAtIndex:number - 1];
    [view.pdf goToPage:page];
    NSString *query = text ? [NSString stringWithUTF8String:text] : @"";
    if (query.length == 0 || page.string.length == 0) return;
    NSRange range = [page.string rangeOfString:query options:NSCaseInsensitiveSearch | NSDiacriticInsensitiveSearch];
    if (range.location == NSNotFound) return;
    PDFSelection *selection = [page selectionForRange:range];
    selection.color = NSColor.selectedTextBackgroundColor;
    [view.pdf setCurrentSelection:selection animate:NO];
    [view.pdf goToSelection:selection];
}

int me_document_preview_load(void *handle, const char *path, bool pdf) {
    if (!handle || !path) return 0;
    @autoreleasepool {
        MEDocumentPreview *view = (__bridge MEDocumentPreview *)handle;
        [view clearDocument];
        NSString *pathString = [NSString stringWithUTF8String:path];
        if (pathString.length == 0) return 0;
        NSURL *url = [NSURL fileURLWithPath:pathString];
        if (![NSFileManager.defaultManager isReadableFileAtPath:url.path]) return 0;
        if (pdf) {
            PDFDocument *document = [[PDFDocument alloc] initWithURL:url];
            if (!document) return 0;
            if (document.isLocked) return 2;
            if (document.pageCount == 0) return 0;
            view.pdf = [[PDFView alloc] initWithFrame:view.bounds];
            view.pdf.displayMode = kPDFDisplaySinglePageContinuous;
            view.pdf.displayDirection = kPDFDisplayDirectionVertical;
            view.pdf.displaysPageBreaks = YES;
            view.pdf.pageBreakMargins = NSEdgeInsetsMake(4, 0, 4, 0);
            view.pdf.autoScales = NO;
            view.pdf.backgroundColor = NSColor.windowBackgroundColor;
            // Cache the widest page once; resizing must not enumerate a large document.
            for (NSUInteger i = 0; i < document.pageCount; i++) {
                PDFPage *page = [document pageAtIndex:i];
                NSRect box = [page boundsForBox:view.pdf.displayBox];
                CGFloat width = page.rotation % 180 == 0 ? box.size.width : box.size.height;
                view.documentWidth = MAX(view.documentWidth, width);
            }
            view.pdf.document = document;
            view.pdf.hidden = view.occluded;
            [view addSubview:view.pdf];
            [view fitWidth];
            PDFPage *firstPage = [document pageAtIndex:0];
            NSRect firstBounds = [firstPage boundsForBox:view.pdf.displayBox];
            [view.pdf goToDestination:[[PDFDestination alloc] initWithPage:firstPage
                atPoint:NSMakePoint(NSMinX(firstBounds), NSMaxY(firstBounds))]];
        } else {
            view.quickLook = [[QLPreviewView alloc] initWithFrame:view.bounds style:QLPreviewViewStyleNormal];
            if (!view.quickLook) return 0;
            view.quickLook.shouldCloseWithWindow = NO;
            view.quickLook.autostarts = NO;
            view.quickLook.hidden = view.occluded;
            [view addSubview:view.quickLook];
            view.quickLook.previewItem = url;
        }
        [view.scrollStyle prepareContent:view.pdf ?: view.quickLook];
        [view applyOcclusion];
        return 1;
    }
}
void me_document_preview_set_occluded(void *handle, bool occluded) {
    if (!handle) return;
    MEDocumentPreview *view = (__bridge MEDocumentPreview *)handle;
    view.occluded = occluded ? YES : NO;
    [view applyOcclusion];
}
void me_document_preview_restore_focus(void *handle, void *rootHandle) {
    if (!handle) return;
    MEDocumentPreview *view = (__bridge MEDocumentPreview *)handle;
    NSWindow *window = view.window;
    if (!window) return;
    NSResponder *responder = window.firstResponder;
    if (![responder isKindOfClass:NSView.class] || ![(NSView *)responder isDescendantOf:view])
        return;
    if (rootHandle) {
        id candidate = (__bridge id)rootHandle;
        if (![candidate isKindOfClass:NSView.class]) return;
        NSView *root = (NSView *)candidate;
        if (root.window != window) return;
        [window makeFirstResponder:root];
        return;
    }
    NSView *target = (view.superview && view.superview.window == window)
        ? view.superview
        : window.contentView;
    if (target && target != view && ![target isDescendantOf:view])
        [window makeFirstResponder:target];
}
void me_document_preview_appearance(void *handle, bool dark, double radius) {
    MEDocumentPreview *view = (__bridge MEDocumentPreview *)handle;
    view.appearance = [NSAppearance appearanceNamed:dark ? NSAppearanceNameDarkAqua : NSAppearanceNameAqua];
    view.layer.cornerRadius = MAX(0, radius);
    [view.appearance performAsCurrentDrawingAppearance:^{ view.pdf.backgroundColor = NSColor.windowBackgroundColor; }];
}
void me_document_preview_bottom_corners(void *handle, double radius, bool leftRounded, bool rightRounded) {
    MEDocumentPreview *view = (__bridge MEDocumentPreview *)handle;
    BOOL flipped = view.isFlipped || view.layer.geometryFlipped;
    CACornerMask mask = 0;
    if (leftRounded) mask |= flipped ? kCALayerMinXMaxYCorner : kCALayerMinXMinYCorner;
    if (rightRounded) mask |= flipped ? kCALayerMaxXMaxYCorner : kCALayerMaxXMinYCorner;
    view.layer.maskedCorners = mask;
    view.layer.cornerRadius = mask != 0 ? MAX(0, radius) : 0;
}
void me_document_preview_scrollbars(void *handle, double width, uint32_t thumb, uint32_t hover, uint32_t pressed) {
    MEDocumentPreview *view = (__bridge MEDocumentPreview *)handle;
    [view.scrollStyle setWidth:width thumb:thumb hover:hover pressed:pressed];
}
void me_document_preview_clear(void *handle) { [(__bridge MEDocumentPreview *)handle clearDocument]; }
void me_document_preview_destroy(void *handle) {
    MEDocumentPreview *view = (__bridge_transfer MEDocumentPreview *)handle;
    if (view.keyMonitor) {
        [NSEvent removeMonitor:view.keyMonitor];
        view.keyMonitor = nil;
    }
    view.callback = nullptr;
    [view clearDocument];
    [view removeFromSuperview];
}
}

// Non-activating menu windows leave keyboard dispatch on the owner's AwAUI view.
// Keep the preview rendered, but intercept input before dispatch to PDF/QL/AV.
static BOOL MEIsMenuPreview(NSResponder *target, NSView *root) {
    if (!root || ![target isKindOfClass:NSView.class]) return NO;
    BOOL preview = NO;
    for (NSView *v = (NSView *)target; v; v = v.superview) {
        if (v == root) return preview;
        if ([v isKindOfClass:MEDocumentPreview.class] || [v isKindOfClass:NSClassFromString(@"MEVideoPreview")])
            preview = YES;
    }
    return NO;
}

typedef void (*MEMenuDismiss)(void);
@interface MEMenuInput : NSObject
@property(nonatomic, weak) NSWindow *owner;
@property(nonatomic, weak) NSView *root;
@property(nonatomic, weak) NSView *previous;
@property(nonatomic, strong) id monitor;
@property(nonatomic) MEMenuDismiss dismiss;
@end

@implementation MEMenuInput
- (BOOL)takeFocus {
    NSWindow *owner = self.owner;
    NSView *root = self.root;
    if (!owner || root.window != owner) return NO;
    NSResponder *target = owner.firstResponder;
    if (!MEIsMenuPreview(target, root)) return YES;
    self.previous = (NSView *)target;
    return [owner makeFirstResponder:root] && owner.firstResponder == root;
}
- (BOOL)hitsPreview:(NSPoint)point {
    NSView *root = self.root;
    if (!root || root.window != self.owner) return NO;
    return MEIsMenuPreview([root hitTest:[root.superview convertPoint:point fromView:nil]], root);
}
- (NSEvent *)filter:(NSEvent *)event {
    if (!self.dismiss || !self.owner || event.window != self.owner ||
        ![self hitsPreview:event.locationInWindow]) return event;
    if (event.type != NSEventTypeScrollWheel) self.dismiss();
    return nil;
}
- (void)ownerEnded:(NSNotification *)note {
    if (note.object != self.owner || !self.dismiss) return;
    if ([note.name isEqual:NSWindowWillCloseNotification]) self.previous = nil;
    self.dismiss();
}
- (void)finish {
    self.dismiss = nullptr;
    [NSNotificationCenter.defaultCenter removeObserver:self];
    if (self.monitor) [NSEvent removeMonitor:self.monitor];
    self.monitor = nil;
    NSWindow *owner = self.owner;
    NSView *previous = self.previous;
    self.previous = nil;
    if (owner && owner.firstResponder == self.root && self.root.window == owner &&
        previous.window == owner && MEIsMenuPreview(previous, self.root) && !previous.hiddenOrHasHiddenAncestor)
        [owner makeFirstResponder:previous];
}
@end

extern "C" void *me_menu_input_begin(void *handle, MEMenuDismiss dismiss) {
    MEMenuInput *scope = [MEMenuInput new];
    scope.root = (__bridge NSView *)handle;
    scope.owner = scope.root.window;
    if (![scope takeFocus]) { [scope finish]; return nullptr; }
    scope.dismiss = dismiss;
    __weak MEMenuInput *weakScope = scope;
    scope.monitor = [NSEvent addLocalMonitorForEventsMatchingMask:
        NSEventMaskLeftMouseDown | NSEventMaskRightMouseDown | NSEventMaskOtherMouseDown | NSEventMaskScrollWheel
        handler:^NSEvent *(NSEvent *event) {
            MEMenuInput *live = weakScope;
            return live ? [live filter:event] : event;
        }];
    if (!scope.monitor) { [scope finish]; return nullptr; }
    for (NSString *name in @[NSWindowWillCloseNotification, NSWindowDidResignKeyNotification,
                             NSWindowWillMiniaturizeNotification])
        [NSNotificationCenter.defaultCenter addObserver:scope selector:@selector(ownerEnded:) name:name object:scope.owner];
    return (__bridge_retained void *)scope;
}

extern "C" void me_menu_input_end(void *token) {
    MEMenuInput *scope = (__bridge_transfer MEMenuInput *)token;
    [scope finish];
}
