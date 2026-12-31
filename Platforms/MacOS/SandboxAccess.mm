#import <AppKit/AppKit.h>
#include <pwd.h>
#include <unistd.h>
#import <Security/Security.h>
#import <Quartz/Quartz.h>
#import <CoreServices/CoreServices.h>
#include <sys/xattr.h>
#include <sys/attr.h>
#include <sys/stat.h>
#include <sys/resource.h>
#include <sys/mount.h>
#include <sys/clonefile.h>
#include <copyfile.h>
#include <removefile.h>
#include <sys/vnode.h>
#include <fcntl.h>
#include <errno.h>
#include <limits.h>
#include <string.h>
#include <dirent.h>
#include <algorithm>
#include <atomic>
#include <mutex>
#include <string>
#include <vector>

@interface MEPreviewSource : NSObject <QLPreviewPanelDataSource>
@property(nonatomic, strong) NSURL *url;
@end
@implementation MEPreviewSource
- (NSInteger)numberOfPreviewItemsInPreviewPanel:(QLPreviewPanel *)panel { return 1; }
- (id<QLPreviewItem>)previewPanel:(QLPreviewPanel *)panel previewItemAtIndex:(NSInteger)index { return self.url; }
@end
static MEPreviewSource *MEPreview;

static char *MEString(NSString *value) { return value ? strdup(value.UTF8String) : nullptr; }
// Resolve existing prefixes with POSIX realpath. Foundation can shorten /private/tmp
// only for existing files, which gives new children a different authorization root.
static NSString *MERealPath(NSString *path, int depth = 0) {
    if (depth > 40) return nil;
    char *resolved = realpath(path.fileSystemRepresentation, nullptr);
    if (resolved) {
        NSString *value = [NSString stringWithUTF8String:resolved]; free(resolved); return value;
    }
    NSArray<NSString *> *parts = path.pathComponents;
    NSString *current = @"/";
    for (NSUInteger index = 1; index < parts.count; index++) {
        NSString *candidate = [current stringByAppendingPathComponent:parts[index]];
        struct stat status;
        if (lstat(candidate.fileSystemRepresentation, &status) == 0 && S_ISLNK(status.st_mode)) {
            char target[PATH_MAX + 1];
            ssize_t size = readlink(candidate.fileSystemRepresentation, target, PATH_MAX);
            if (size < 0 || size == PATH_MAX) return nil;
            target[size] = 0;
            NSString *link = [NSString stringWithUTF8String:target];
            NSString *next = link.isAbsolutePath ? link : [current stringByAppendingPathComponent:link];
            for (NSUInteger remaining = index + 1; remaining < parts.count; remaining++)
                next = [next stringByAppendingPathComponent:parts[remaining]];
            return MERealPath(next.stringByStandardizingPath, depth + 1);
        }
        current = candidate;
    }
    return current;
}
extern "C" {
char *me_user_home() { return strdup(getpwuid(getuid())->pw_dir); }
char *me_directory_entry_name(const char *path) {
    struct attrlist attributes = {};
    attributes.bitmapcount = ATTR_BIT_MAP_COUNT;
    attributes.commonattr = ATTR_CMN_NAME;
    struct {
        uint32_t size;
        attrreference_t name;
        char storage[NAME_MAX * 4 + 1];
    } result = {};
    if (getattrlist(path, &attributes, &result, sizeof(result), FSOPT_NOFOLLOW) != 0
        || result.name.attr_length <= 1) return nullptr;
    const char *name = reinterpret_cast<const char *>(&result.name) + result.name.attr_dataoffset;
    return strdup(name);
}
char *me_display_name(const char *path) {
    @autoreleasepool {
        if (!path || !*path) return nullptr;
        NSString *nsPath = [NSString stringWithUTF8String:path];
        if (!nsPath) return nullptr;
        NSString *display = [NSFileManager.defaultManager displayNameAtPath:nsPath];
        return display.length > 0 ? MEString(display) : nullptr;
    }
}
char *me_temporary_directory() { @autoreleasepool { return MEString(NSTemporaryDirectory()); } }
char *me_plist_value(const char *path, const char *key) {
    @autoreleasepool {
        NSDictionary *plist = [NSDictionary dictionaryWithContentsOfURL:[NSURL fileURLWithPath:[NSString stringWithUTF8String:path]]];
        return MEString([plist[[NSString stringWithUTF8String:key]] description]);
    }
}
bool me_open_file(const char *path, const char *bundle) {
    @autoreleasepool {
        NSURL *url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
        if (!bundle) return [NSWorkspace.sharedWorkspace openURL:url];
        NSURL *application = [NSWorkspace.sharedWorkspace URLForApplicationWithBundleIdentifier:[NSString stringWithUTF8String:bundle]];
        if (!application) return false;
        [NSWorkspace.sharedWorkspace openURLs:@[url] withApplicationAtURL:application
            configuration:[NSWorkspaceOpenConfiguration configuration] completionHandler:nil];
        return true;
    }
}
bool me_open_files(const char **paths, int count, const char *bundle) {
    @autoreleasepool {
        if (count <= 0) return true;
        NSWorkspace *workspace = NSWorkspace.sharedWorkspace;
        NSMutableArray<NSURL *> *urls = [NSMutableArray arrayWithCapacity:count];
        for (int i = 0; i < count; i++) {
            if (paths[i]) [urls addObject:[NSURL fileURLWithPath:[NSString stringWithUTF8String:paths[i]]]];
        }
        if (urls.count == 0) return true;
        if (bundle) {
            NSURL *application = [workspace URLForApplicationWithBundleIdentifier:[NSString stringWithUTF8String:bundle]];
            if (!application) return false;
            [workspace openURLs:urls withApplicationAtURL:application
                configuration:[NSWorkspaceOpenConfiguration configuration] completionHandler:nil];
            return true;
        }

        NSMutableDictionary<NSURL *, NSMutableArray<NSURL *> *> *documentsByApp = [NSMutableDictionary dictionary];
        bool allSuccess = true;
        for (NSURL *url in urls) {
            NSURL *application = [url.pathExtension caseInsensitiveCompare:@"app"] == NSOrderedSame
                ? nil : [workspace URLForApplicationToOpenURL:url];
            if (!application) {
                if (![workspace openURL:url]) allSuccess = false;
                continue;
            }

            NSMutableArray<NSURL *> *documents = documentsByApp[application];
            if (!documents) {
                documents = [NSMutableArray array];
                documentsByApp[application] = documents;
            }
            [documents addObject:url];
        }
        for (NSURL *application in documentsByApp) {
            [workspace openURLs:documentsByApp[application] withApplicationAtURL:application
                configuration:[NSWorkspaceOpenConfiguration configuration] completionHandler:nil];
        }
        return allSuccess;
    }
}
void me_reveal_file(const char *path) {
    @autoreleasepool { [NSWorkspace.sharedWorkspace activateFileViewerSelectingURLs:@[[NSURL fileURLWithPath:[NSString stringWithUTF8String:path]]]]; }
}
void me_reveal_files(const char **paths, int count) {
    @autoreleasepool {
        if (count <= 0) return;
        NSMutableArray<NSURL *> *urls = [NSMutableArray arrayWithCapacity:count];
        for (int i = 0; i < count; i++) {
            if (paths[i]) [urls addObject:[NSURL fileURLWithPath:[NSString stringWithUTF8String:paths[i]]]];
        }
        if (urls.count > 0) {
            [NSWorkspace.sharedWorkspace activateFileViewerSelectingURLs:urls];
        }
    }
}
void me_quicklook_show(const char *path) {
    @autoreleasepool {
        MEPreview = [MEPreviewSource new]; MEPreview.url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
        QLPreviewPanel *panel = QLPreviewPanel.sharedPreviewPanel; panel.dataSource = MEPreview;
        [panel reloadData]; [panel makeKeyAndOrderFront:nil];
    }
}
bool me_quicklook_visible() { return QLPreviewPanel.sharedPreviewPanelExists && QLPreviewPanel.sharedPreviewPanel.visible; }
void me_quicklook_close() {
    if (QLPreviewPanel.sharedPreviewPanelExists) { [QLPreviewPanel.sharedPreviewPanel orderOut:nil]; QLPreviewPanel.sharedPreviewPanel.dataSource = nil; }
    MEPreview = nil;
}
char *me_app_icon(const char *path, int size) {
    @autoreleasepool {
        NSImage *icon = [NSWorkspace.sharedWorkspace iconForFile:[NSString stringWithUTF8String:path]];
        if (!icon) return nullptr;
        NSBitmapImageRep *bitmap = [[NSBitmapImageRep alloc] initWithBitmapDataPlanes:nil pixelsWide:size pixelsHigh:size
            bitsPerSample:8 samplesPerPixel:4 hasAlpha:YES isPlanar:NO colorSpaceName:NSDeviceRGBColorSpace bytesPerRow:0 bitsPerPixel:0];
        NSGraphicsContext *context = [NSGraphicsContext graphicsContextWithBitmapImageRep:bitmap];
        [NSGraphicsContext saveGraphicsState];
        NSGraphicsContext.currentContext = context;
        [icon drawInRect:NSMakeRect(0, 0, size, size) fromRect:NSZeroRect operation:NSCompositingOperationSourceOver fraction:1.0];
        [NSGraphicsContext restoreGraphicsState];
        return MEString([[bitmap representationUsingType:NSBitmapImageFileTypePNG properties:@{}] base64EncodedStringWithOptions:0]);
    }
}
char *me_app_path(const char *bundle) {
    @autoreleasepool { return MEString([NSWorkspace.sharedWorkspace URLForApplicationWithBundleIdentifier:[NSString stringWithUTF8String:bundle]].path); }
}
char *me_default_app(const char *path) {
    @autoreleasepool { return MEString([NSWorkspace.sharedWorkspace URLForApplicationToOpenURL:[NSURL fileURLWithPath:[NSString stringWithUTF8String:path]]].path); }
}
char *me_registered_apps(const char *path) {
    @autoreleasepool {
        NSMutableArray *apps = [NSMutableArray array];
        for (NSURL *url in [NSWorkspace.sharedWorkspace URLsForApplicationsToOpenURL:[NSURL fileURLWithPath:[NSString stringWithUTF8String:path]]]) {
            NSBundle *bundle = [NSBundle bundleWithURL:url];
            if (bundle.bundleIdentifier) [apps addObject:@{@"name":url.URLByDeletingPathExtension.lastPathComponent,
                @"bundleId":bundle.bundleIdentifier, @"appPath":url.path}];
        }
        NSData *json = [NSJSONSerialization dataWithJSONObject:apps options:0 error:nil];
        return MEString([[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding]);
    }
}
// -1 means unreadable, 0 is an ordinary directory, 1 is a package.
static int MEReadDirectoryPackage(const char *path, NSArray *keys, char **applicationPath) {
    *applicationPath = nullptr;
    NSURL *url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path] isDirectory:YES];
    NSDictionary *values = [url resourceValuesForKeys:keys error:nil];
    if ([values[NSURLIsSymbolicLinkKey] boolValue]) {
        url = url.URLByResolvingSymlinksInPath;
        values = [url resourceValuesForKeys:keys error:nil];
    }
    NSNumber *package = values[NSURLIsPackageKey];
    if (!package || [values[NSURLIsSymbolicLinkKey] boolValue]) return -1;
    if (!package.boolValue) return 0;
    if ([values[NSURLIsApplicationKey] boolValue]) *applicationPath = MEString(url.path);
    return 1;
}

static NSArray *MEPackageKeys() {
    static NSArray *keys = @[NSURLIsPackageKey, NSURLIsApplicationKey, NSURLIsSymbolicLinkKey];
    return keys;
}

int me_directory_package(const char *path, char **applicationPath) {
    @autoreleasepool { return MEReadDirectoryPackage(path, MEPackageKeys(), applicationPath); }
}

int64_t me_application_size(const char *path);

void me_directory_packages(const char *const *paths, int count, int *statuses, char **applicationPaths, int64_t *sizes) {
    @autoreleasepool {
        NSArray *keys = MEPackageKeys();
        const int workers = MIN(8, (count + 15) / 16);
        if (count == 0) return;
        void (^read)(size_t) = ^(size_t worker) {
            @autoreleasepool {
                for (int i = (int)worker; i < count; i += workers) {
                    statuses[i] = MEReadDirectoryPackage(paths[i], keys, &applicationPaths[i]);
                    sizes[i] = applicationPaths[i] ? me_application_size(applicationPaths[i]) : 0;
                }
            }
        };
        if (workers == 1) read(0);
        else dispatch_apply(workers, dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), read);
    }
}
int64_t me_application_size(const char *path) {
    @autoreleasepool {
        MDItemRef item = MDItemCreate(kCFAllocatorDefault, (__bridge CFStringRef)[NSString stringWithUTF8String:path]);
        if (!item) return -1;
        id value = CFBridgingRelease(MDItemCopyAttribute(item, kMDItemFSSize));
        CFRelease(item);
        // Newly created, unindexed packages can report 1 before their size is known.
        int64_t size = [value isKindOfClass:NSNumber.class] ? [value longLongValue] : -1;
        return size > 1 ? size : -1;
    }
}
bool me_volume_space(const char *path, int64_t *available, int64_t *freeSpace, int64_t *total) {
    @autoreleasepool {
        NSURL *url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]].URLByResolvingSymlinksInPath;
        NSNumber *freeValue = nil, *totalValue = nil, *importantValue = nil;
        if (![url getResourceValue:&freeValue forKey:NSURLVolumeAvailableCapacityKey error:nil] ||
            ![url getResourceValue:&totalValue forKey:NSURLVolumeTotalCapacityKey error:nil] ||
            !freeValue || !totalValue || freeValue.longLongValue < 0 || totalValue.longLongValue < 0)
            return false;
        // Some external/network volumes do not provide a reclaimable-space estimate.
        [url getResourceValue:&importantValue forKey:NSURLVolumeAvailableCapacityForImportantUsageKey error:nil];
        *freeSpace = freeValue.longLongValue;
        *total = totalValue.longLongValue;
        *available = MAX(*freeSpace, importantValue ? importantValue.longLongValue : *freeSpace);
        return true;
    }
}
char *me_metadata(const char *path) {
    @autoreleasepool {
        MDItemRef item = MDItemCreate(kCFAllocatorDefault, (__bridge CFStringRef)[NSString stringWithUTF8String:path]);
        if (!item) return nullptr;
        NSArray *names = CFBridgingRelease(MDItemCopyAttributeNames(item));
        NSDictionary *attributes = CFBridgingRelease(MDItemCopyAttributes(item, (__bridge CFArrayRef)names));
        CFRelease(item);
        NSMutableString *text = [NSMutableString string];
        for (NSString *key in attributes) [text appendFormat:@"%@ = %@\n", key, attributes[key]];
        return MEString(text);
    }
}
char *me_owner_group(const char *path) {
    @autoreleasepool {
        NSDictionary *attributes = [NSFileManager.defaultManager attributesOfItemAtPath:[NSString stringWithUTF8String:path] error:nil];
        return MEString([NSString stringWithFormat:@"%@ %@", attributes[NSFileOwnerAccountName] ?: @"--", attributes[NSFileGroupOwnerAccountName] ?: @"--"]);
    }
}
char *me_xattr_names(const char *path) {
    @autoreleasepool {
        ssize_t size = listxattr(path, nullptr, 0, 0); if (size <= 0) return nullptr;
        std::vector<char> bytes(size); size = listxattr(path, bytes.data(), bytes.size(), 0); if (size < 0) return nullptr;
        NSMutableArray *names = [NSMutableArray array];
        for (ssize_t offset = 0; offset < size; offset += strlen(bytes.data() + offset) + 1)
            [names addObject:[NSString stringWithUTF8String:bytes.data() + offset]];
        return MEString([names componentsJoinedByString:@"\n"]);
    }
}
char *me_storage_path(bool cache) {
    @autoreleasepool {
        return MEString(NSSearchPathForDirectoriesInDomains(cache ? NSCachesDirectory : NSApplicationSupportDirectory,
                                                          NSUserDomainMask, YES).firstObject);
    }
}
char *me_pick_test_directory(const char *path) {
    @autoreleasepool {
        NSOpenPanel *panel = [NSOpenPanel openPanel];
        panel.canChooseDirectories = YES; panel.canChooseFiles = NO; panel.allowsMultipleSelection = NO;
        panel.directoryURL = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
        panel.message = @"选择本次临时测试文件夹以验证真实 App Sandbox。";
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        [NSApp activateIgnoringOtherApps:YES];
        if ([panel runModal] != NSModalResponseOK) return nullptr;
        if (![panel.URL.path.stringByStandardizingPath isEqualToString:[NSString stringWithUTF8String:path].stringByStandardizingPath]) return nullptr;
        NSData *data = [panel.URL bookmarkDataWithOptions:NSURLBookmarkCreationWithSecurityScope
            includingResourceValuesForKeys:nil relativeToURL:nil error:nil];
        return MEString([data base64EncodedStringWithOptions:0]);
    }
}
char *me_bookmark_create(const char *path, bool explicitScope) {
    @autoreleasepool {
        NSURL *url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
        NSError *error = nil;
        NSData *data = [url bookmarkDataWithOptions:explicitScope ? NSURLBookmarkCreationWithSecurityScope : 0
                    includingResourceValuesForKeys:nil relativeToURL:nil error:&error];
        return MEString([data base64EncodedStringWithOptions:0]);
    }
}
void *me_bookmark_open(const char *bookmark, char **path, char **refreshed, bool *stale) {
    @autoreleasepool {
        NSData *data = [[NSData alloc] initWithBase64EncodedString:[NSString stringWithUTF8String:bookmark] options:0];
        BOOL wasStale = NO;
        NSURL *url = [NSURL URLByResolvingBookmarkData:data
            options:NSURLBookmarkResolutionWithSecurityScope | NSURLBookmarkResolutionWithoutUI
            relativeToURL:nil bookmarkDataIsStale:&wasStale error:nil];
        *stale = wasStale;
        if (!url || ![url startAccessingSecurityScopedResource]) return nullptr;
        *path = MEString(url.path);
        if (wasStale) *refreshed = MEString([[url bookmarkDataWithOptions:NSURLBookmarkCreationWithSecurityScope
            includingResourceValuesForKeys:nil relativeToURL:nil error:nil] base64EncodedStringWithOptions:0]);
        return (__bridge_retained void *)url;
    }
}
void me_bookmark_close(void *scope) {
    NSURL *url = (__bridge_transfer NSURL *)scope;
    [url stopAccessingSecurityScopedResource];
}
char *me_real_path(const char *path) {
    @autoreleasepool { return MEString(MERealPath([NSString stringWithUTF8String:path])); }
}
char *me_trash(const char *path) {
    @autoreleasepool {
        NSError *error = nil;
        if ([[NSFileManager defaultManager] trashItemAtURL:[NSURL fileURLWithPath:[NSString stringWithUTF8String:path]]
            resultingItemURL:nil error:&error]) return nullptr;
        return MEString(error.localizedDescription ?: @"无法移入废纸篓。");
    }
}
char *me_trash_result(const char *path, char **result) {
    @autoreleasepool {
        NSError *error = nil; NSURL *destination = nil;
        if ([[NSFileManager defaultManager] trashItemAtURL:[NSURL fileURLWithPath:[NSString stringWithUTF8String:path]]
            resultingItemURL:&destination error:&error]) { *result = MEString(destination.path); return nullptr; }
        *result = nullptr;
        return MEString(error.localizedDescription ?: @"无法移入废纸篓。");
    }
}
static bool MEIsCancelled(const int *cancel_flag) {
    return cancel_flag && __atomic_load_n(cancel_flag, __ATOMIC_ACQUIRE) != 0;
}
static void MERecordRootError(std::mutex &err_mutex, int &first_err, int err) {
    if (err == 0) return;
    std::lock_guard<std::mutex> lock(err_mutex);
    if (first_err == 0 || (first_err == ENOTEMPTY && err != ENOTEMPTY))
        first_err = err;
}
static int MEUnlinkPathWithUnlock(const char *path, bool is_dir) {
    int rc = is_dir ? rmdir(path) : unlink(path);
    if (rc == 0) return 0;
    int err = errno;
    if (err == ENOENT) return 0;
    if (err == EPERM || err == EACCES) {
        struct stat st;
        if (lstat(path, &st) == 0 && (st.st_flags & UF_IMMUTABLE) != 0 && (st.st_flags & SF_IMMUTABLE) == 0) {
            if (lchflags(path, st.st_flags & ~UF_IMMUTABLE) == 0) {
                rc = is_dir ? rmdir(path) : unlink(path);
                if (rc == 0) return 0;
                err = errno;
                if (err == ENOENT) return 0;
            }
        }
    }
    return err;
}
static int MEUnlinkAtWithUnlock(int dirfd, const std::string &dir_path, const char *name, int flags) {
    if (unlinkat(dirfd, name, flags) == 0) return 0;
    int err = errno;
    if (err == ENOENT) return 0;
    if (err == EPERM || err == EACCES) {
        struct stat st;
        if (fstatat(dirfd, name, &st, AT_SYMLINK_NOFOLLOW) == 0
            && (st.st_flags & UF_IMMUTABLE) != 0 && (st.st_flags & SF_IMMUTABLE) == 0) {
            std::string full = dir_path;
            if (!full.empty() && full.back() != '/') full.push_back('/');
            full.append(name);
            if (lchflags(full.c_str(), st.st_flags & ~UF_IMMUTABLE) == 0) {
                if (unlinkat(dirfd, name, flags) == 0) return 0;
                err = errno;
                if (err == ENOENT) return 0;
            }
        }
    }
    return err;
}
static int MERemoveTreeFastCore(const char *path, const int *cancel_flag,
    std::atomic<int> *done_counter, int *done_out, bool allow_parallel = true) {
    if (!path || !path[0]) return EINVAL;
    if (MEIsCancelled(cancel_flag)) return ECANCELED;

    struct stat root_st;
    if (lstat(path, &root_st) != 0)
        return errno == ENOENT ? 0 : errno;
    if (!S_ISDIR(root_st.st_mode)) {
        int err = MEUnlinkPathWithUnlock(path, false);
        if (err == 0 && done_counter) {
            int done = done_counter->fetch_add(1, std::memory_order_relaxed) + 1;
            if (done_out) __atomic_store_n(done_out, done, __ATOMIC_RELEASE);
        }
        return err;
    }

    // BFS level-by-level traversal keeps open FDs bounded to <= worker count
    // while using open/fdopendir/unlinkat to avoid per-entry full-path resolution.
    std::vector<std::vector<std::string>> levels;
    levels.push_back(std::vector<std::string>{ std::string(path) });
    std::mutex err_mutex;
    std::mutex *err_mutex_ptr = &err_mutex;
    int first_err = 0;
    int *first_err_ptr = &first_err;
    dispatch_queue_t queue = dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0);

    while (!levels.back().empty()) {
        if (MEIsCancelled(cancel_flag)) return ECANCELED;
        const std::vector<std::string> &current = levels.back();
        const std::vector<std::string> *current_ptr = &current;
        std::vector<std::string> next_level;
        std::vector<std::string> *next_level_ptr = &next_level;
        std::mutex next_mutex;
        std::mutex *next_mutex_ptr = &next_mutex;
        std::atomic<size_t> next_index(0);
        std::atomic<size_t> *next_index_ptr = &next_index;
        size_t workers = allow_parallel ? std::min<size_t>(current.size(), 8) : 1;

        // Pass pointers into the ObjC++ block because blocks capture locals by const value.
        dispatch_apply(workers, queue, ^(size_t) {
            std::vector<std::string> local_dirs;
            while (true) {
                if (MEIsCancelled(cancel_flag)) return;
                size_t idx = next_index_ptr->fetch_add(1, std::memory_order_relaxed);
                if (idx >= current_ptr->size()) break;
                const std::string &dir_path = (*current_ptr)[idx];
                int fd = open(dir_path.c_str(), O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
                if (fd < 0) {
                    int open_err = errno;
                    if (open_err != ENOENT) MERecordRootError(*err_mutex_ptr, *first_err_ptr, open_err);
                    continue;
                }
                DIR *dir = fdopendir(fd);
                if (!dir) {
                    int dir_err = errno;
                    close(fd);
                    MERecordRootError(*err_mutex_ptr, *first_err_ptr, dir_err);
                    continue;
                }
                struct dirent *entry;
                while ((entry = readdir(dir)) != nullptr) {
                    if (MEIsCancelled(cancel_flag)) break;
                    const char *name = entry->d_name;
                    if (name[0] == '.' && (name[1] == '\0' || (name[1] == '.' && name[2] == '\0')))
                        continue;
                    bool is_dir = false;
                    if (entry->d_type == DT_DIR) {
                        is_dir = true;
                    } else if (entry->d_type == DT_UNKNOWN) {
                        struct stat child_st;
                        if (fstatat(fd, name, &child_st, AT_SYMLINK_NOFOLLOW) == 0)
                            is_dir = S_ISDIR(child_st.st_mode);
                        else if (errno != ENOENT) {
                            MERecordRootError(*err_mutex_ptr, *first_err_ptr, errno);
                            continue;
                        }
                    }
                    if (is_dir) {
                        std::string child = dir_path;
                        if (!child.empty() && child.back() != '/') child.push_back('/');
                        child.append(name);
                        local_dirs.push_back(child);
                    } else {
                        int err = MEUnlinkAtWithUnlock(fd, dir_path, name, 0);
                        if (err != 0) MERecordRootError(*err_mutex_ptr, *first_err_ptr, err);
                        else if (done_counter) {
                            int done = done_counter->fetch_add(1, std::memory_order_relaxed) + 1;
                            if (done_out && (done & 31) == 0)
                                __atomic_store_n(done_out, done, __ATOMIC_RELEASE);
                        }
                    }
                }
                closedir(dir);
            }
            if (!local_dirs.empty()) {
                std::lock_guard<std::mutex> lock(*next_mutex_ptr);
                next_level_ptr->insert(next_level_ptr->end(), local_dirs.begin(), local_dirs.end());
            }
        });

        if (MEIsCancelled(cancel_flag)) return ECANCELED;
        if (next_level.empty()) break;
        levels.push_back(std::move(next_level));
    }

    for (size_t i = levels.size(); i > 0; --i) {
        if (MEIsCancelled(cancel_flag)) return ECANCELED;
        const std::vector<std::string> &batch = levels[i - 1];
        const std::vector<std::string> *batch_ptr = &batch;
        size_t workers = allow_parallel && batch.size() >= 8 ? 8 : 1;
        std::atomic<size_t> next_index(0);
        std::atomic<size_t> *next_index_ptr = &next_index;
        dispatch_apply(workers, queue, ^(size_t) {
            while (true) {
                if (MEIsCancelled(cancel_flag)) return;
                size_t idx = next_index_ptr->fetch_add(1, std::memory_order_relaxed);
                if (idx >= batch_ptr->size()) break;
                int err = MEUnlinkPathWithUnlock((*batch_ptr)[idx].c_str(), true);
                if (err != 0) MERecordRootError(*err_mutex_ptr, *first_err_ptr, err);
            }
        });
    }

    if (done_counter && done_out)
        __atomic_store_n(done_out, done_counter->load(std::memory_order_relaxed), __ATOMIC_RELEASE);
    return MEIsCancelled(cancel_flag) ? ECANCELED : first_err;
}
bool me_is_writable(const char *path) {
    if (!path || !path[0]) return true;
    if (access(path, W_OK) == 0) return true;
    int err = errno;
    return err != EACCES && err != EPERM && err != EROFS;
}
static std::string MEResolveHomeTrash(const char *home_path) {
    if (home_path && home_path[0]) {
        std::string home(home_path);
        while (home.size() > 1 && home.back() == '/') home.pop_back();
        return home + "/.Trash";
    }
    struct passwd *pw = getpwuid(getuid());
    if (pw && pw->pw_dir && pw->pw_dir[0])
        return std::string(pw->pw_dir) + "/.Trash";
    return std::string();
}
bool me_can_empty_trash_direct(const char *home_path) {
    std::string primary = MEResolveHomeTrash(home_path);
    if (primary.empty()) return false;
    DIR *dir = opendir(primary.c_str());
    if (dir) {
        closedir(dir);
        return true;
    }
    return errno != EACCES && errno != EPERM;
}
static int MEExtractTrashErrorCode(NSError *error) {
    if (!error) return 0;
    if ([error.domain isEqualToString:NSPOSIXErrorDomain])
        return (int)error.code;
    NSError *underlying = error.userInfo[NSUnderlyingErrorKey];
    if ([underlying isKindOfClass:[NSError class]] && [underlying.domain isEqualToString:NSPOSIXErrorDomain])
        return (int)underlying.code;
    if ([error.domain isEqualToString:NSCocoaErrorDomain]
        && (error.code == NSFileWriteNoPermissionError || error.code == NSFileReadNoPermissionError))
        return EACCES;
    return 0;
}
void me_trash_many_ex(const char **paths, int count, char **out_destinations, char **out_errors,
    int *out_error_codes, int *out_states, const int *cancel_flag, int *done_out) {
    if (!paths || count <= 0) return;
    for (int i = 0; i < count; ++i) {
        out_destinations[i] = nullptr;
        out_errors[i] = nullptr;
        if (out_error_codes) out_error_codes[i] = 0;
        if (out_states) out_states[i] = 0;
    }
    std::atomic<int> next_index(0);
    std::atomic<int> *next_index_ptr = &next_index;
    std::atomic<int> completed(0);
    std::atomic<int> *completed_ptr = &completed;
    size_t workers = std::min<size_t>((size_t)count, 8);
    dispatch_queue_t queue = dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0);
    dispatch_apply(workers, queue, ^(size_t) {
        while (true) {
            if (MEIsCancelled(cancel_flag)) return;
            int i = next_index_ptr->fetch_add(1, std::memory_order_relaxed);
            if (i >= count) break;
            @autoreleasepool {
                const char *src = paths[i];
                if (!src || !src[0]) {
                    if (out_states) out_states[i] = 1;
                } else {
                    NSString *pathStr = [NSString stringWithUTF8String:src];
                    if (!pathStr) {
                        out_destinations[i] = nullptr;
                        out_errors[i] = MEString(@"路径编码无效。");
                        if (out_error_codes) out_error_codes[i] = EINVAL;
                    } else {
                        NSFileManager *fm = [NSFileManager new];
                        NSError *error = nil;
                        NSURL *destination = nil;
                        if ([fm trashItemAtURL:[NSURL fileURLWithPath:pathStr]
                              resultingItemURL:&destination error:&error]) {
                            out_destinations[i] = MEString(destination.path);
                            out_errors[i] = nullptr;
                            if (out_error_codes) out_error_codes[i] = 0;
                        } else {
                            out_destinations[i] = nullptr;
                            out_errors[i] = MEString(error.localizedDescription ?: @"无法移入废纸篓。");
                            if (out_error_codes) out_error_codes[i] = MEExtractTrashErrorCode(error);
                        }
                    }
                    if (out_states) out_states[i] = 1;
                }
            }
            int done = completed_ptr->fetch_add(1, std::memory_order_relaxed) + 1;
            if (done_out) __atomic_store_n(done_out, done, __ATOMIC_RELEASE);
        }
    });
}
void me_trash_many(const char **paths, int count, char **out_destinations, char **out_errors) {
    me_trash_many_ex(paths, count, out_destinations, out_errors, nullptr, nullptr, nullptr, nullptr);
}
int me_remove_recursive(const char *path) {
    if (!path || !path[0]) return EINVAL;
    removefile_state_t state = removefile_state_alloc();
    int rc = removefile(path, state, REMOVEFILE_RECURSIVE);
    int err = rc == 0 ? 0 : errno;
    removefile_state_free(state);
    return err;
}
int me_remove_tree_fast(const char *path, const int *cancel_flag, int *done_out) {
    std::atomic<int> done_counter(0);
    return MERemoveTreeFastCore(path, cancel_flag, &done_counter, done_out);
}
int me_empty_trash_direct(const char *home_path, const int *cancel_flag, int *done_out,
    int *total_out, int *failed_out) {
    if (done_out) __atomic_store_n(done_out, 0, __ATOMIC_RELEASE);
    if (total_out) __atomic_store_n(total_out, 0, __ATOMIC_RELEASE);
    if (failed_out) __atomic_store_n(failed_out, 0, __ATOMIC_RELEASE);
    if (MEIsCancelled(cancel_flag)) return ECANCELED;

    std::vector<std::string> trash_roots;
    std::string primary = MEResolveHomeTrash(home_path);
    if (!primary.empty()) trash_roots.push_back(primary);

    uid_t uid = getuid();
    DIR *volumes = opendir("/Volumes");
    if (volumes) {
        std::string uid_text = std::to_string((unsigned long long)uid);
        struct dirent *vol;
        while ((vol = readdir(volumes)) != nullptr) {
            const char *name = vol->d_name;
            if (name[0] == '.' && (name[1] == '\0' || (name[1] == '.' && name[2] == '\0')))
                continue;
            trash_roots.push_back(std::string("/Volumes/") + name + "/.Trashes/" + uid_text);
        }
        closedir(volumes);
    }

    std::vector<std::string> items;
    bool opened_any = false;
    int permission_err = 0;
    for (size_t r = 0; r < trash_roots.size(); ++r) {
        if (MEIsCancelled(cancel_flag)) return ECANCELED;
        const std::string &root = trash_roots[r];
        DIR *dir = opendir(root.c_str());
        if (!dir) {
            int err = errno;
            if (r == 0 && (err == EACCES || err == EPERM))
                return err;
            if (err == EACCES || err == EPERM)
                permission_err = err;
            continue;
        }
        opened_any = true;
        struct dirent *entry;
        while ((entry = readdir(dir)) != nullptr) {
            const char *name = entry->d_name;
            if (name[0] == '.' && (name[1] == '\0' || (name[1] == '.' && name[2] == '\0')))
                continue;
            items.push_back(root + "/" + name);
        }
        closedir(dir);
    }

    if (!opened_any && permission_err != 0)
        return permission_err;
    if (total_out) __atomic_store_n(total_out, (int)items.size(), __ATOMIC_RELEASE);
    if (items.empty()) {
        if (permission_err != 0)
            return permission_err;
        return 0;
    }

    const std::vector<std::string> *items_ptr = &items;
    std::atomic<size_t> next_index(0);
    std::atomic<size_t> *next_index_ptr = &next_index;
    std::atomic<int> done_items(0);
    std::atomic<int> *done_items_ptr = &done_items;
    std::atomic<int> failed_items(0);
    std::atomic<int> *failed_items_ptr = &failed_items;
    size_t workers = std::min<size_t>(items.size(), 8);
    dispatch_queue_t queue = dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0);
    dispatch_apply(workers, queue, ^(size_t) {
        while (true) {
            if (MEIsCancelled(cancel_flag)) return;
            size_t idx = next_index_ptr->fetch_add(1, std::memory_order_relaxed);
            if (idx >= items_ptr->size()) break;
            int err = MERemoveTreeFastCore((*items_ptr)[idx].c_str(), cancel_flag, nullptr, nullptr, false);
            if (err != 0 && err != ECANCELED)
                failed_items_ptr->fetch_add(1, std::memory_order_relaxed);
            int done = done_items_ptr->fetch_add(1, std::memory_order_relaxed) + 1;
            if (done_out) __atomic_store_n(done_out, done, __ATOMIC_RELEASE);
        }
    });

    if (failed_out) __atomic_store_n(failed_out, failed_items.load(std::memory_order_relaxed), __ATOMIC_RELEASE);
    if (MEIsCancelled(cancel_flag)) return ECANCELED;
    return permission_err != 0 ? permission_err : 0;
}
typedef int (*me_bulk_dir_callback)(
    const char *name,
    int name_len,
    uint32_t obj_type,
    uint32_t bsd_flags,
    int64_t size,
    int64_t mtime_sec,
    int64_t mtime_nsec,
    int64_t ctime_sec,
    int64_t ctime_nsec,
    void *context);
int me_enumerate_dir_bulk(const char *path, me_bulk_dir_callback callback, void *context) {
    if (!path || !callback) return EINVAL;
    int fd = open(path, O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    if (fd < 0) return errno;

    struct attrlist list;
    memset(&list, 0, sizeof(list));
    list.bitmapcount = ATTR_BIT_MAP_COUNT;
    list.commonattr = ATTR_CMN_RETURNED_ATTRS | ATTR_CMN_NAME | ATTR_CMN_ERROR | ATTR_CMN_OBJTYPE
        | ATTR_CMN_CRTIME | ATTR_CMN_MODTIME | ATTR_CMN_FLAGS;
    list.fileattr = ATTR_FILE_DATALENGTH;

    const size_t bufSize = 256 * 1024;
    std::vector<uint8_t> buffer(bufSize);
    int result = 0;

    for (;;) {
        int count = getattrlistbulk(fd, &list, buffer.data(), bufSize, 0);
        if (count == 0) break;
        if (count < 0) {
            result = errno;
            break;
        }
        const uint8_t *bufferEnd = buffer.data() + bufSize;
        const uint8_t *cursor = buffer.data();
        for (int i = 0; i < count; i++) {
            if ((size_t)(bufferEnd - cursor) < sizeof(uint32_t) + sizeof(attribute_set_t)) {
                result = EIO;
                goto done;
            }
            uint32_t entryLen = 0;
            memcpy(&entryLen, cursor, sizeof(uint32_t));
            if (entryLen < sizeof(uint32_t) + sizeof(attribute_set_t)
                || entryLen > (size_t)(bufferEnd - cursor)) {
                result = EIO;
                goto done;
            }
            const uint8_t *field = cursor + sizeof(uint32_t);
            const uint8_t *entryEnd = cursor + entryLen;
            cursor = entryEnd;

            attribute_set_t returned;
            memcpy(&returned, field, sizeof(attribute_set_t));
            field += sizeof(attribute_set_t);

            const char *namePtr = nullptr;
            int nameLen = 0;
            if (returned.commonattr & ATTR_CMN_NAME) {
                if ((size_t)(entryEnd - field) < sizeof(attrreference_t)) continue;
                attrreference_t ref;
                memcpy(&ref, field, sizeof(attrreference_t));
                if (ref.attr_dataoffset < 0 || (size_t)ref.attr_dataoffset > (size_t)(entryEnd - field)) {
                    field += sizeof(attrreference_t);
                    continue;
                }
                const uint8_t *strStart = field + ref.attr_dataoffset;
                if (ref.attr_length > (size_t)(entryEnd - strStart)) {
                    field += sizeof(attrreference_t);
                    continue;
                }
                namePtr = (const char *)strStart;
                nameLen = (int)ref.attr_length;
                if (nameLen > 0 && namePtr[nameLen - 1] == '\0') nameLen--;
                field += sizeof(attrreference_t);
            }

            uint32_t objType = VNON;
            if (returned.commonattr & ATTR_CMN_OBJTYPE) {
                if ((size_t)(entryEnd - field) < sizeof(uint32_t)) continue;
                memcpy(&objType, field, sizeof(uint32_t));
                field += sizeof(uint32_t);
            }

            struct timespec crtime = {0, 0};
            if (returned.commonattr & ATTR_CMN_CRTIME) {
                if ((size_t)(entryEnd - field) < sizeof(struct timespec)) continue;
                memcpy(&crtime, field, sizeof(struct timespec));
                field += sizeof(struct timespec);
            }

            struct timespec modtime = {0, 0};
            if (returned.commonattr & ATTR_CMN_MODTIME) {
                if ((size_t)(entryEnd - field) < sizeof(struct timespec)) continue;
                memcpy(&modtime, field, sizeof(struct timespec));
                field += sizeof(struct timespec);
            }

            uint32_t bsdFlags = 0;
            if (returned.commonattr & ATTR_CMN_FLAGS) {
                if ((size_t)(entryEnd - field) < sizeof(uint32_t)) continue;
                memcpy(&bsdFlags, field, sizeof(uint32_t));
                field += sizeof(uint32_t);
            }

            if (returned.commonattr & ATTR_CMN_ERROR) {
                if ((size_t)(entryEnd - field) < sizeof(uint32_t)) continue;
                uint32_t errVal = 0;
                memcpy(&errVal, field, sizeof(uint32_t));
                field += sizeof(uint32_t);
                if (errVal != 0) continue;
            }

            int64_t dataLen = 0;
            if (returned.fileattr & ATTR_FILE_DATALENGTH) {
                if ((size_t)(entryEnd - field) < sizeof(int64_t)) continue;
                memcpy(&dataLen, field, sizeof(int64_t));
                field += sizeof(int64_t);
            }

            if (!namePtr || nameLen <= 0) continue;
            if (callback(namePtr, nameLen, objType, bsdFlags, dataLen,
                         (int64_t)modtime.tv_sec, (int64_t)modtime.tv_nsec,
                         (int64_t)crtime.tv_sec, (int64_t)crtime.tv_nsec, context) == 0) {
                result = ECANCELED;
                goto done;
            }
        }
    }

done:
    close(fd);
    return result;
}
int me_open_regular_read(const char *path) {
    int descriptor = open(path, O_RDONLY | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC);
    if (descriptor < 0) return -1;
    struct stat status;
    if (fstat(descriptor, &status) != 0) {
        int failure = errno; close(descriptor); errno = failure; return -1;
    }
    if (!S_ISREG(status.st_mode)) {
        close(descriptor); errno = ENOTSUP; return -1;
    }
    return descriptor;
}
// Let the SDK select the correct Darwin stat ABI for each architecture.
int me_read_nofollow_file_type(const char *path, int *type) {
    struct stat status;
    if (lstat(path, &status) != 0) return errno;
    *type = status.st_mode & S_IFMT;
    return 0;
}
static char *MEFileIdentity(const struct stat &status) {
    return MEString([NSString stringWithFormat:@"%llu:%llu:%lld:%ld", (unsigned long long)status.st_dev,
        (unsigned long long)status.st_ino, (long long)status.st_birthtimespec.tv_sec, status.st_birthtimespec.tv_nsec]);
}
char *me_file_identity(const char *path) {
    @autoreleasepool {
        struct stat status;
        if (lstat(path, &status) != 0) return nullptr;
        return MEFileIdentity(status);
    }
}
char *me_file_identity_handle(intptr_t descriptor) {
    @autoreleasepool {
        struct stat status;
        if (fstat((int)descriptor, &status) != 0) return nullptr;
        return MEFileIdentity(status);
    }
}
bool me_volume_copy_caps(const char *path, uint64_t *dev_out, int *supports_rename_excl, int *supports_clone) {
    struct stat st;
    struct statfs sfs;
    if (stat(path, &st) != 0 || statfs(path, &sfs) != 0) return false;
    *dev_out = (uint64_t)st.st_dev;
    const char *fs = sfs.f_fstypename;
    if (strcasecmp(fs, "exfat") == 0 || strcasecmp(fs, "msdos") == 0 || strcasecmp(fs, "fat") == 0
        || strcasecmp(fs, "ntfs") == 0 || strcasecmp(fs, "smbfs") == 0 || strcasecmp(fs, "webdav") == 0
        || strcasecmp(fs, "cddafs") == 0 || strcasecmp(fs, "udf") == 0) {
        *supports_rename_excl = 0;
        *supports_clone = 0;
    } else if (strcasecmp(fs, "apfs") == 0) {
        *supports_rename_excl = 1;
        *supports_clone = 1;
    } else {
        *supports_rename_excl = 1;
        *supports_clone = 0;
    }
    return true;
}
void me_configure_copy_fds(intptr_t src_fd, intptr_t dst_fd, int64_t file_size, int use_nocache, int preallocate) {
    if (src_fd >= 0) {
        if (use_nocache != 0) fcntl((int)src_fd, F_NOCACHE, 1);
        else fcntl((int)src_fd, F_RDAHEAD, 1);
    }
    if (dst_fd >= 0) {
        if (use_nocache != 0) fcntl((int)dst_fd, F_NOCACHE, 1);
        if (preallocate != 0 && file_size > 0) {
            fstore_t store = {};
            store.fst_flags = F_ALLOCATECONTIG | F_ALLOCATEALL;
            store.fst_posmode = F_PEOFPOSMODE;
            store.fst_offset = 0;
            store.fst_length = file_size;
            if (fcntl((int)dst_fd, F_PREALLOCATE, &store) != 0) {
                store.fst_flags = F_ALLOCATEALL;
                fcntl((int)dst_fd, F_PREALLOCATE, &store);
            }
        }
    }
}
int me_clone_file_nofollow(const char *src, const char *dst) {
    if (clonefile(src, dst, CLONE_NOFOLLOW) == 0) return 0;
    return errno;
}
int me_fstat_check(intptr_t descriptor, uint64_t *dev_out, uint64_t *ino_out,
                   int64_t *size_out, int64_t *mtime_sec_out, int64_t *mtime_nsec_out) {
    struct stat status;
    if (fstat((int)descriptor, &status) != 0) return errno;
    *dev_out = (uint64_t)status.st_dev;
    *ino_out = (uint64_t)status.st_ino;
    *size_out = (int64_t)status.st_size;
    *mtime_sec_out = (int64_t)status.st_mtimespec.tv_sec;
    *mtime_nsec_out = (int64_t)status.st_mtimespec.tv_nsec;
    return 0;
}
typedef int (*me_copy_progress_cb)(int64_t copied, void *ctx);
struct MEFCopyContext {
    me_copy_progress_cb cb;
    void *user_ctx;
    int64_t last_copied;
    int cancelled;
};
static int me_fcopyfile_status_cb(int what, int stage, copyfile_state_t st,
                                  const char *, const char *, void *arg) {
    auto *ctx = static_cast<MEFCopyContext *>(arg);
    if (what == COPYFILE_COPY_DATA && stage == COPYFILE_PROGRESS) {
        off_t copied = 0;
        if (copyfile_state_get(st, COPYFILE_STATE_COPIED, &copied) == 0) {
            ctx->last_copied = (int64_t)copied;
            if (ctx->cb && ctx->cb((int64_t)copied, ctx->user_ctx) != 0) {
                ctx->cancelled = 1;
                return COPYFILE_QUIT;
            }
        }
    }
    return COPYFILE_CONTINUE;
}
int me_fcopyfile_data(intptr_t src_fd, intptr_t dst_fd, int64_t file_size, int use_nocache,
                      me_copy_progress_cb progress_cb, void *ctx, int64_t *copied_out) {
    if (copied_out) *copied_out = 0;
    if (use_nocache != 0) {
        fcntl((int)src_fd, F_NOCACHE, 1);
        fcntl((int)dst_fd, F_NOCACHE, 1);
    } else {
        fcntl((int)src_fd, F_RDAHEAD, 1);
    }
    copyfile_state_t state = copyfile_state_alloc();
    if (!state) return ENOMEM;

    uint32_t block_size = file_size >= (64LL * 1024 * 1024)
        ? (uint32_t)(4 * 1024 * 1024)
        : (uint32_t)(1 * 1024 * 1024);
    copyfile_state_set(state, COPYFILE_STATE_BSIZE, &block_size);

    MEFCopyContext cctx = { progress_cb, ctx, 0, 0 };
    if (progress_cb) {
        copyfile_state_set(state, COPYFILE_STATE_STATUS_CB, (void *)&me_fcopyfile_status_cb);
        copyfile_state_set(state, COPYFILE_STATE_STATUS_CTX, &cctx);
    }

    int rc = fcopyfile((int)src_fd, (int)dst_fd, state, COPYFILE_DATA);
    int err = rc == 0 ? 0 : errno;
    off_t final_copied = 0;
    if (copyfile_state_get(state, COPYFILE_STATE_COPIED, &final_copied) == 0 && final_copied > cctx.last_copied)
        cctx.last_copied = (int64_t)final_copied;
    copyfile_state_free(state);

    if (copied_out) *copied_out = cctx.last_copied;
    if (cctx.cancelled) return ECANCELED;
    return err;
}
int me_open_copy_input(const char *path) {
    return open(path, O_RDONLY | O_CLOEXEC);
}
int me_open_copy_output(const char *path, int create_new) {
    int flags = O_RDWR | O_CLOEXEC;
    if (create_new != 0) flags |= O_CREAT | O_EXCL;
    return open(path, flags, 0666);
}
bool me_eject_volume(const char *path, char **failure) {
    @autoreleasepool {
        *failure = nullptr;
        NSURL *url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
        NSError *error = nil;
        if ([NSWorkspace.sharedWorkspace unmountAndEjectDeviceAtURL:url error:&error]) return true;
        NSMutableArray *errors = [NSMutableArray array];
        NSNumber *processId = nil;
        for (NSError *current = error; current && errors.count < 8; current = current.userInfo[NSUnderlyingErrorKey]) {
            [errors addObject:@{@"domain": current.domain, @"code": @(current.code)}];
            if (!processId) processId = current.userInfo[NSFileManagerUnmountDissentingProcessIdentifierErrorKey];
        }
        NSMutableDictionary *details = [@{@"errors": errors} mutableCopy];
        if (error.localizedDescription) details[@"message"] = error.localizedDescription;
        if (processId) details[@"processId"] = processId;
        NSData *json = [NSJSONSerialization dataWithJSONObject:details options:0 error:nil];
        *failure = MEString([[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding]);
        return false;
    }
}
bool me_is_dataless(const char *path) {
    if (!path || !path[0]) return false;
    struct stat st;
    if (lstat(path, &st) != 0) return false;
    return S_ISREG(st.st_mode) && (st.st_flags & SF_DATALESS) != 0;
}
int me_get_dataless_materialization_policy() {
    return getiopolicy_np(IOPOL_TYPE_VFS_MATERIALIZE_DATALESS_FILES, IOPOL_SCOPE_THREAD);
}
int me_set_dataless_materialization_policy(int policy) {
    return setiopolicy_np(IOPOL_TYPE_VFS_MATERIALIZE_DATALESS_FILES, IOPOL_SCOPE_THREAD, policy);
}
char *me_icloud_drive_path() {
    struct passwd *pw = getpwuid(getuid());
    if (!pw || !pw->pw_dir || !pw->pw_dir[0]) return nullptr;
    @autoreleasepool {
        NSString *home = [NSString stringWithUTF8String:pw->pw_dir];
        NSString *drive = [home stringByAppendingPathComponent:@"Library/Mobile Documents/com~apple~CloudDocs"];
        return MEString(drive);
    }
}
char *me_cloud_start_download(const char *path) {
    if (!path || !path[0]) return MEString(@"文件路径无效。");
    @autoreleasepool {
        NSURL *url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
        NSError *error = nil;
        if ([[NSFileManager defaultManager] startDownloadingUbiquitousItemAtURL:url error:&error])
            return nullptr;
        return MEString(error.localizedDescription ?: @"无法启动 iCloud 下载。");
    }
}
char *me_cloud_evict(const char *path) {
    if (!path || !path[0]) return MEString(@"文件路径无效。");
    @autoreleasepool {
        NSURL *url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
        NSError *error = nil;
        if ([[NSFileManager defaultManager] evictUbiquitousItemAtURL:url error:&error])
            return nullptr;
        return MEString(error.localizedDescription ?: @"无法移除本地下载。");
    }
}
// Returns: 0 = Local, 1 = CloudOnly, 2 = Downloading, 3 = Error, -1 = Unavailable.
int me_cloud_download_state(const char *path, char **out_error) {
    if (out_error) *out_error = nullptr;
    if (!path || !path[0]) return -1;
    struct stat st;
    if (lstat(path, &st) != 0) return -1;
    if (!S_ISREG(st.st_mode)) return 0;
    bool dataless = (st.st_flags & SF_DATALESS) != 0;
    if (!dataless) return 0;
    @autoreleasepool {
        NSURL *url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
        NSNumber *isDownloading = nil;
        NSError *downloadError = nil;
        NSString *status = nil;
        [url getResourceValue:&status forKey:NSURLUbiquitousItemDownloadingStatusKey error:nil];
        [url getResourceValue:&isDownloading forKey:NSURLUbiquitousItemIsDownloadingKey error:nil];
        [url getResourceValue:&downloadError forKey:NSURLUbiquitousItemDownloadingErrorKey error:nil];
        if (downloadError) {
            if (out_error) *out_error = MEString(downloadError.localizedDescription ?: @"iCloud 下载失败。");
            return 3;
        }
        if (status && [status isEqualToString:NSURLUbiquitousItemDownloadingStatusCurrent])
            return 0;
        if (isDownloading && isDownloading.boolValue)
            return 2;
        return 1;
    }
}
static bool MEFolderContainsDatalessEntry(const char *dirPath) {
    int fd = open(dirPath, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (fd < 0) return false;
    DIR *dir = fdopendir(fd);
    if (!dir) { close(fd); return false; }
    bool found = false;
    int scanned = 0;
    struct dirent *entry;
    while ((entry = readdir(dir)) != nullptr && scanned < 256) {
        const char *name = entry->d_name;
        if (name[0] == '.' && (name[1] == '\0' || (name[1] == '.' && name[2] == '\0')))
            continue;
        scanned++;
        struct stat st;
        if (fstatat(dirfd(dir), name, &st, AT_SYMLINK_NOFOLLOW) == 0
            && (st.st_flags & SF_DATALESS) != 0) {
            found = true;
            break;
        }
    }
    closedir(dir);
    return found;
}
static NSString *MEResolveICloudContainerDisplayName(NSURL *containerURL, NSURL *docsURL) {
    NSString *name = nil;
    [docsURL getResourceValue:&name forKey:NSURLUbiquitousItemContainerDisplayNameKey error:nil];
    if (name.length > 0) return name;
    [containerURL getResourceValue:&name forKey:NSURLUbiquitousItemContainerDisplayNameKey error:nil];
    if (name.length > 0) return name;
    [docsURL getResourceValue:&name forKey:NSURLLocalizedNameKey error:nil];
    if (name.length > 0 && ![name isEqualToString:@"Documents"]) return name;
    [containerURL getResourceValue:&name forKey:NSURLLocalizedNameKey error:nil];
    if (name.length > 0) return name;
    NSString *fallback = [NSFileManager.defaultManager displayNameAtPath:docsURL.path];
    if (fallback.length > 0 && ![fallback isEqualToString:@"Documents"]) return fallback;
    return containerURL.lastPathComponent;
}
char *me_icloud_container_display_name(const char *path) {
    if (!path || !path[0]) return nullptr;
    @autoreleasepool {
        NSURL *docsURL = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path] isDirectory:YES];
        NSURL *containerURL = docsURL.URLByDeletingLastPathComponent;
        return MEString(MEResolveICloudContainerDisplayName(containerURL, docsURL));
    }
}
char *me_enumerate_icloud_containers() {
    struct passwd *pw = getpwuid(getuid());
    if (!pw || !pw->pw_dir || !pw->pw_dir[0]) return MEString(@"[]");
    @autoreleasepool {
        NSString *home = [NSString stringWithUTF8String:pw->pw_dir];
        NSString *mobileDocs = [home stringByAppendingPathComponent:@"Library/Mobile Documents"];
        NSURL *baseURL = [NSURL fileURLWithPath:mobileDocs isDirectory:YES];
        NSFileManager *fm = NSFileManager.defaultManager;
        NSArray<NSURL *> *children = [fm contentsOfDirectoryAtURL:baseURL
            includingPropertiesForKeys:@[NSURLIsDirectoryKey, NSURLIsHiddenKey]
            options:NSDirectoryEnumerationSkipsHiddenFiles error:nil];
        if (!children) return MEString(@"[]");

        NSMutableArray<NSDictionary *> *results = [NSMutableArray array];
        for (NSURL *containerURL in children) {
            NSString *folderName = containerURL.lastPathComponent;
            if (!folderName.length || [folderName hasPrefix:@"."]
                || [folderName isEqualToString:@"com~apple~CloudDocs"])
                continue;
            NSNumber *isDir = nil, *isHidden = nil;
            [containerURL getResourceValue:&isDir forKey:NSURLIsDirectoryKey error:nil];
            [containerURL getResourceValue:&isHidden forKey:NSURLIsHiddenKey error:nil];
            if (!isDir.boolValue || isHidden.boolValue) continue;

            NSURL *docsURL = [containerURL URLByAppendingPathComponent:@"Documents" isDirectory:YES];
            struct stat docsSt;
            if (lstat(docsURL.fileSystemRepresentation, &docsSt) != 0) continue;
            if (!S_ISDIR(docsSt.st_mode) || (docsSt.st_flags & UF_HIDDEN) != 0) continue;

            NSString *displayName = MEResolveICloudContainerDisplayName(containerURL, docsURL);
            bool isCloudOnly = (docsSt.st_flags & SF_DATALESS) != 0
                || MEFolderContainsDatalessEntry(docsURL.fileSystemRepresentation);

            [results addObject:@{
                @"path": docsURL.path ?: @"",
                @"name": displayName ?: folderName,
                @"mtimeSec": @((int64_t)docsSt.st_mtimespec.tv_sec),
                @"ctimeSec": @((int64_t)docsSt.st_birthtimespec.tv_sec),
                @"isCloudOnly": @(isCloudOnly)
            }];
        }
        NSData *json = [NSJSONSerialization dataWithJSONObject:results options:0 error:nil];
        if (!json) return MEString(@"[]");
        return MEString([[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding]);
    }
}
void me_string_free(void *string) { free(string); }
}
