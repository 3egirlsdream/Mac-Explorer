import Darwin
import Foundation

// Implicit security-scoped bookmarks transfer the parent's user-selected grants.
// Retain the resolved URLs until helper exit; the OS also enforces the inherited sandbox.
func acquireHelperFileAccess() -> [URL] {
    guard let text = ProcessInfo.processInfo.environment["MACEXPLORER_FILE_BOOKMARKS"],
          let json = text.data(using: .utf8),
          let bookmarks = try? JSONDecoder().decode([String].self, from: json) else { return [] }
    return bookmarks.compactMap { bookmark in
        guard let data = Data(base64Encoded: bookmark) else { return nil }
        var stale = false
        return try? URL(resolvingBookmarkData: data, options: [.withoutUI], relativeTo: nil,
                        bookmarkDataIsStale: &stale)
    }
}

private struct HelperParentLifecycleGuard {
    let processSource: DispatchSourceProcess?
    let stdinSource: DispatchSourceRead?
}

private func installParentLifecycleGuard() -> HelperParentLifecycleGuard {
    guard ProcessInfo.processInfo.environment["MACEXPLORER_EXIT_WITH_PARENT"] == "1" else {
        return HelperParentLifecycleGuard(processSource: nil, stdinSource: nil)
    }

    // App-launched helpers never interact with a controlling terminal; prevent PTY job-control stops.
    signal(SIGTTIN, SIG_IGN)
    signal(SIGTTOU, SIG_IGN)
    signal(SIGTSTP, SIG_IGN)

    let parentPid = getppid()
    if parentPid <= 1 {
        _exit(0)
    }

    let queue = DispatchQueue(label: "com.macexplorer.helper.parent-guard", qos: .utility)
    let processSource = DispatchSource.makeProcessSource(
        identifier: parentPid,
        eventMask: .exit,
        queue: queue)
    processSource.setEventHandler { _exit(0) }
    processSource.resume()

    if getppid() != parentPid {
        _exit(0)
    }

    // Watch redirected stdin pipe EOF as a sandbox-safe fallback when EVFILT_PROC is restricted.
    // Server mode consumes stdin for its line-delimited JSON protocol and exits when readLine() hits EOF.
    var stdinSource: DispatchSourceRead?
    var st = stat()
    if !CommandLine.arguments.contains("--server")
        && fstat(STDIN_FILENO, &st) == 0 && (st.st_mode & S_IFMT) == S_IFIFO {
        let source = DispatchSource.makeReadSource(fileDescriptor: STDIN_FILENO, queue: queue)
        source.setEventHandler {
            var byte: UInt8 = 0
            let count = Darwin.read(STDIN_FILENO, &byte, 1)
            if count == 0 || (count < 0 && errno != EINTR && errno != EAGAIN) {
                _exit(0)
            }
        }
        source.resume()
        stdinSource = source
    }

    return HelperParentLifecycleGuard(processSource: processSource, stdinSource: stdinSource)
}

private let helperParentLifecycleGuard = installParentLifecycleGuard()
let helperFileAccess = acquireHelperFileAccess()
