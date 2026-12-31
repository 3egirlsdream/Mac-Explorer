using System;
using System.Collections.Generic;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services.Preview;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class MacNativePreviewOcclusionParityTests
{
    private static readonly IntPtr FakeView1 = new(0x5101);
    private static readonly IntPtr OwnerWindowAView = new(0x700A);
    private static readonly IntPtr OwnerWindowBView = new(0x700B);

    private sealed class FakeMacDocumentPreviewNativeAdapter : IMacDocumentPreviewNativeAdapter
    {
        public bool IsSupported { get; set; } = true;
        public int LoadResultToReturn { get; set; } = 1;
        public IntPtr NextViewHandle { get; set; } = FakeView1;

        public List<string> CallLog { get; } = [];
        public List<(IntPtr View, bool NavigationKeys, AwDocumentPreviewHost.KeyCallback Callback)> CreateCalls { get; } = [];
        public List<(IntPtr View, string Path, bool IsPdf)> LoadCalls { get; } = [];
        public List<(IntPtr View, int Page, string Query)> NavigateCalls { get; } = [];
        public List<(IntPtr View, bool Occluded)> SetOccludedCalls { get; } = [];
        public List<(IntPtr View, IntPtr OwnerRootView)> RestoreFocusCalls { get; } = [];
        public List<IntPtr> ClearCalls { get; } = [];
        public List<IntPtr> DestroyCalls { get; } = [];

        public Dictionary<IntPtr, bool> ViewOccludedState { get; } = [];

        public IntPtr Create(AwDocumentPreviewHost.KeyCallback callback, bool navigationKeys)
        {
            var handle = NextViewHandle;
            NextViewHandle = new IntPtr(NextViewHandle.ToInt64() + 1);
            ViewOccludedState[handle] = false;
            CreateCalls.Add((handle, navigationKeys, callback));
            CallLog.Add($"create:{handle.ToInt64():X}");
            return handle;
        }

        public int Load(IntPtr view, string path, bool isPdf)
        {
            LoadCalls.Add((view, path, isPdf));
            CallLog.Add($"load:{view.ToInt64():X}:{path}");
            return LoadResultToReturn;
        }

        public void Navigate(IntPtr view, int page, string text)
        {
            NavigateCalls.Add((view, page, text));
            CallLog.Add($"navigate:{view.ToInt64():X}:{page}:{text}");
        }

        public void SetOccluded(IntPtr view, bool occluded)
        {
            ViewOccludedState[view] = occluded;
            SetOccludedCalls.Add((view, occluded));
            CallLog.Add($"occlude:{view.ToInt64():X}:{(occluded ? "true" : "false")}");
        }

        public void ApplyAppearance(
            IntPtr view,
            bool dark,
            double cornerRadius,
            bool hasBottomCorners,
            double bottomCornerRadius,
            bool roundBottomLeft,
            bool roundBottomRight,
            double scrollbarWidth,
            uint thumb,
            uint hover,
            uint pressed)
        {
        }

        public void RestoreFocus(IntPtr view, IntPtr ownerRootView)
        {
            RestoreFocusCalls.Add((view, ownerRootView));
            CallLog.Add($"restore-focus:{view.ToInt64():X}:{ownerRootView.ToInt64():X}");
        }

        public void Clear(IntPtr view)
        {
            ClearCalls.Add(view);
            CallLog.Add($"clear:{view.ToInt64():X}");
        }

        public void Destroy(IntPtr view)
        {
            DestroyCalls.Add(view);
            ViewOccludedState.Remove(view);
            CallLog.Add($"destroy:{view.ToInt64():X}");
        }
    }

    private static FileSystemEntry MakeMockEntry(string fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName);
        return new FileSystemEntry
        {
            Name = fileName,
            FullPath = $"/mock/fkfinder-mac-occlusion/{fileName}",
            Extension = ext,
            Size = 2048,
            LastModified = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            IsDirectory = false,
            IconKey = "file-doc"
        };
    }

    private static InfoPanelNativePreviewRequest MakeMacRequest(
        string fileName,
        InfoPanelNativePreviewKind kind,
        bool isOccluded)
    {
        var entry = MakeMockEntry(fileName);
        return new InfoPanelNativePreviewRequest(
            Entry: entry,
            FilePath: entry.FullPath,
            DisplayExtension: entry.Extension,
            HostKind: PreviewHostKind.InfoPanel,
            Kind: kind,
            NavigationKeysEnabled: false,
            IsOccluded: isOccluded,
            IsExpanded: false,
            IsDarkTheme: false,
            CornerRadius: 10.0,
            MaxPixels: 900);
    }

    [Fact]
    public void InitialOccludedBeforeCreate_AppliesToLateCreatedView_WithoutReloadOrRecreation()
    {
        var adapter = new FakeMacDocumentPreviewNativeAdapter();
        var request = MakeMacRequest("report.docx", InfoPanelNativePreviewKind.MacDocument, isOccluded: true);
        var outcomes = new List<PreviewOutcome>();

        using var handle = new MacDocumentNativePreviewHandle(
            request,
            nativeAdapterOverride: adapter,
            ownerNativeViewProvider: () => OwnerWindowAView,
            isUiThread: () => true,
            uiDispatcher: static a => a());
        handle.OutcomeChanged += outcomes.Add;

        // Before Build creates the native NSView, occlusion state is stored without calling native APIs.
        Assert.True(handle.HostComponent.IsOccluded);
        Assert.Empty(adapter.CreateCalls);
        Assert.Empty(adapter.LoadCalls);
        Assert.Empty(adapter.SetOccludedCalls);

        // Late creation via Build applies initial occluded=true BEFORE load and preserves NativeViewHost layout.
        var built = handle.HostComponent.BuildForTest();
        Assert.IsType<NativeViewHost>(built);

        var created = Assert.Single(adapter.CreateCalls);
        Assert.False(created.NavigationKeys);
        Assert.Single(adapter.LoadCalls);
        Assert.Equal([(created.View, true)], adapter.SetOccludedCalls);
        Assert.True(adapter.ViewOccludedState[created.View]);
        Assert.Equal(
            [
                $"create:{created.View.ToInt64():X}",
                $"occlude:{created.View.ToInt64():X}:true",
                $"load:{created.View.ToInt64():X}:{request.FilePath}"
            ],
            adapter.CallLog);
        Assert.Equal([PreviewOutcomeKind.Ready], outcomes.ConvertAll(static o => o.Kind));

        // Un-occluding shows the already-loaded view with zero reload or recreation.
        handle.SetOccluded(false);
        Assert.False(handle.HostComponent.IsOccluded);
        Assert.Equal([(created.View, true), (created.View, false)], adapter.SetOccludedCalls);
        Assert.False(adapter.ViewOccludedState[created.View]);
        Assert.Single(adapter.CreateCalls);
        Assert.Single(adapter.LoadCalls);
        Assert.Empty(adapter.ClearCalls);
        Assert.Empty(adapter.DestroyCalls);
    }

    [Fact]
    public void LateCreation_OcclusionToggledBeforeBuild_AppliesFinalStateOnceOnCreate()
    {
        var adapter = new FakeMacDocumentPreviewNativeAdapter();
        var host = new AwDocumentPreviewHost(
            "/mock/fkfinder-mac-occlusion/deck.pptx",
            isPdf: false,
            onKey: null,
            nativeAdapter: adapter,
            ownerNativeViewProvider: () => OwnerWindowAView,
            isUiThread: () => true,
            uiDispatcher: static a => a());

        host.SetOccluded(true);
        host.SetOccluded(false);
        host.SetOccluded(true);

        Assert.True(host.IsOccluded);
        Assert.Empty(adapter.CreateCalls);
        Assert.Empty(adapter.SetOccludedCalls);

        var built = host.BuildForTest();
        Assert.IsType<NativeViewHost>(built);

        var created = Assert.Single(adapter.CreateCalls);
        Assert.Equal([(created.View, true)], adapter.SetOccludedCalls);
        Assert.Single(adapter.LoadCalls);

        host.Dispose();
    }

    [Fact]
    public void RepeatedOcclusionToggle_WhileSamePath_NeverReloadsOrDestroys_AndSuppressesOccludedKeys()
    {
        var adapter = new FakeMacDocumentPreviewNativeAdapter();
        var receivedKeys = new List<ushort>();
        var host = new AwDocumentPreviewHost(
            "/mock/fkfinder-mac-occlusion/notes.rtf",
            isPdf: false,
            onKey: receivedKeys.Add,
            nativeAdapter: adapter,
            ownerNativeViewProvider: () => OwnerWindowAView,
            isUiThread: () => true,
            uiDispatcher: static a => a());

        Assert.IsType<NativeViewHost>(host.BuildForTest());
        var created = Assert.Single(adapter.CreateCalls);
        Assert.Empty(adapter.SetOccludedCalls);

        host.SetOccluded(true);
        host.SetOccluded(true); // Duplicate value must be a no-op.
        Assert.IsType<NativeViewHost>(host.BuildForTest());
        created.Callback(49); // Key event while occluded must be dropped.
        Assert.Empty(receivedKeys);

        host.SetOccluded(false);
        host.SetOccluded(false); // Duplicate value must be a no-op.
        Assert.IsType<NativeViewHost>(host.BuildForTest());
        created.Callback(49); // Key event while visible is forwarded.
        Assert.Equal([(ushort)49], receivedKeys);

        host.SetOccluded(true);
        host.SetOccluded(false);

        Assert.Equal(
            [(created.View, true), (created.View, false), (created.View, true), (created.View, false)],
            adapter.SetOccludedCalls);
        Assert.Single(adapter.CreateCalls);
        Assert.Single(adapter.LoadCalls);
        Assert.Empty(adapter.ClearCalls);
        Assert.Empty(adapter.DestroyCalls);

        host.Dispose();
    }

    [Fact]
    public void PdfOccludedToggle_PreservesPendingAndLivePageAndQuery_WithoutReload()
    {
        if (OperatingSystem.IsWindows())
            return;

        var adapter = new FakeMacDocumentPreviewNativeAdapter();
        var host = new AwDocumentPreviewHost(
            "/mock/fkfinder-mac-occlusion/manual.pdf",
            isPdf: true,
            onKey: null,
            nativeAdapter: adapter,
            ownerNativeViewProvider: () => OwnerWindowAView,
            isUiThread: () => true,
            uiDispatcher: static a => a())
        {
            IsOccluded = true
        };

        // Queue page+query navigation before late creation while occluded.
        host.NavigateTo(4, "quarterly");
        Assert.True(host.PendingNavigateForTest.HasValue);
        Assert.Equal(4, host.PendingNavigateForTest!.Value.Page);
        Assert.Equal("quarterly", host.PendingNavigateForTest.Value.Text);

        Assert.IsType<NativeViewHost>(host.BuildForTest());
        var created = Assert.Single(adapter.CreateCalls);
        Assert.Null(host.PendingNavigateForTest);
        Assert.Equal([(created.View, true)], adapter.SetOccludedCalls);
        Assert.Equal([(created.View, 4, "quarterly")], adapter.NavigateCalls);

        // Toggle occluded -> visible -> occluded -> visible: no reload, no destroy, live navigate works.
        host.SetOccluded(false);
        host.NavigateTo(7, "summary");
        host.SetOccluded(true);
        host.SetOccluded(false);

        Assert.Single(adapter.CreateCalls);
        Assert.Single(adapter.LoadCalls);
        Assert.Empty(adapter.ClearCalls);
        Assert.Empty(adapter.DestroyCalls);
        Assert.Equal(
            [(created.View, 4, "quarterly"), (created.View, 7, "summary")],
            adapter.NavigateCalls);
        Assert.Equal(
            [(created.View, true), (created.View, false), (created.View, true), (created.View, false)],
            adapter.SetOccludedCalls);

        host.Dispose();
    }

    [Fact]
    public void SetOccluded_MarshalsToUiThread_AndDisposedHostIsStrictNoOp()
    {
        var adapter = new FakeMacDocumentPreviewNativeAdapter();
        var isUiThread = true;
        var uiQueue = new Queue<Action>();

        var request = MakeMacRequest("sheet.xlsx", InfoPanelNativePreviewKind.MacDocument, isOccluded: false);
        var handle = new MacDocumentNativePreviewHandle(
            request,
            nativeAdapterOverride: adapter,
            ownerNativeViewProvider: () => OwnerWindowAView,
            isUiThread: () => isUiThread,
            uiDispatcher: uiQueue.Enqueue);

        Assert.IsType<NativeViewHost>(handle.HostComponent.BuildForTest());
        var created = Assert.Single(adapter.CreateCalls);

        // Calling from non-UI thread marshals instead of touching native adapter directly.
        isUiThread = false;
        handle.SetOccluded(true);
        Assert.True(handle.HostComponent.IsOccluded);
        Assert.Empty(adapter.SetOccludedCalls);
        Assert.Single(uiQueue);

        // Draining UI queue applies the native occlusion on the UI thread.
        isUiThread = true;
        uiQueue.Dequeue().Invoke();
        Assert.Equal([(created.View, true)], adapter.SetOccludedCalls);

        // Queue another toggle from off-thread, then dispose BEFORE UI queue drains -> must be no-op.
        isUiThread = false;
        handle.SetOccluded(false);
        Assert.Single(uiQueue);

        isUiThread = true;
        handle.Dispose();
        Assert.Single(adapter.DestroyCalls);

        while (uiQueue.Count > 0)
            uiQueue.Dequeue().Invoke();

        // Further toggles after Dispose on both handle and host are strict no-ops.
        handle.SetOccluded(true);
        handle.HostComponent.SetOccluded(false);
        handle.HostComponent.IsOccluded = true;
        handle.Dispose();

        Assert.Equal([(created.View, true)], adapter.SetOccludedCalls);
        Assert.Single(adapter.CreateCalls);
        Assert.Single(adapter.LoadCalls);
        Assert.Single(adapter.ClearCalls);
        Assert.Single(adapter.DestroyCalls);
        Assert.IsType<Div>(handle.HostComponent.BuildForTest());
    }

    [Fact]
    public void PropsEqualAndAdoptProps_PreserveLoadedInstanceAndOcclusionState()
    {
        var adapter = new FakeMacDocumentPreviewNativeAdapter();
        var host = new AwDocumentPreviewHost(
            "/mock/fkfinder-mac-occlusion/a.docx",
            isPdf: false,
            onKey: null,
            nativeAdapter: adapter,
            ownerNativeViewProvider: () => OwnerWindowAView,
            isUiThread: () => true,
            uiDispatcher: static a => a())
        {
            IsOccluded = false
        };

        Assert.IsType<NativeViewHost>(host.BuildForTest());
        var created = Assert.Single(adapter.CreateCalls);

        // Declarative prop toggle false -> true updates occlusion without reloading.
        var occludedNext = new AwDocumentPreviewHost("/mock/fkfinder-mac-occlusion/a.docx", isPdf: false)
        {
            IsOccluded = true
        };
        Assert.True(host.CanAdoptPropsForTest(occludedNext));
        Assert.False(host.PropsEqualForTest(occludedNext));
        host.AdoptPropsForTest(occludedNext);

        Assert.True(host.IsOccluded);
        Assert.Equal([(created.View, true)], adapter.SetOccludedCalls);
        Assert.Single(adapter.CreateCalls);
        Assert.Single(adapter.LoadCalls);

        // Same explicit occluded state -> PropsEqual returns true.
        var sameOccludedNext = new AwDocumentPreviewHost("/mock/fkfinder-mac-occlusion/a.docx", isPdf: false)
        {
            IsOccluded = true
        };
        Assert.True(host.PropsEqualForTest(sameOccludedNext));

        // Parent re-render that did NOT explicitly set IsOccluded preserves imperative/current occluded=true.
        var implicitNext = new AwDocumentPreviewHost("/mock/fkfinder-mac-occlusion/a.docx", isPdf: false)
        {
            CornerRadius = 14
        };
        Assert.False(host.PropsEqualForTest(implicitNext));
        host.AdoptPropsForTest(implicitNext);
        Assert.True(host.IsOccluded);
        Assert.Equal([(created.View, true)], adapter.SetOccludedCalls);
        Assert.Single(adapter.LoadCalls);

        // Switching to another document while occluded reloads on the same view and keeps occluded=true.
        var otherFileNext = new AwDocumentPreviewHost("/mock/fkfinder-mac-occlusion/b.docx", isPdf: false);
        host.AdoptPropsForTest(otherFileNext);
        Assert.True(host.IsOccluded);
        Assert.Single(adapter.CreateCalls);
        Assert.Equal(2, adapter.LoadCalls.Count);
        Assert.Equal("/mock/fkfinder-mac-occlusion/b.docx", adapter.LoadCalls[1].Path);
        Assert.Equal([(created.View, true)], adapter.SetOccludedCalls);

        // Explicit un-occlude prop restores visibility without reloading.
        var visibleNext = new AwDocumentPreviewHost("/mock/fkfinder-mac-occlusion/b.docx", isPdf: false)
        {
            IsOccluded = false
        };
        Assert.False(host.PropsEqualForTest(visibleNext));
        host.AdoptPropsForTest(visibleNext);
        Assert.False(host.IsOccluded);
        Assert.Equal([(created.View, true), (created.View, false)], adapter.SetOccludedCalls);
        Assert.Equal(2, adapter.LoadCalls.Count);

        // Disposed host rejects prop adoption.
        host.Dispose();
        Assert.False(host.CanAdoptPropsForTest(occludedNext));
        host.AdoptPropsForTest(occludedNext);
        Assert.Equal(2, adapter.LoadCalls.Count);
        Assert.Equal([(created.View, true), (created.View, false)], adapter.SetOccludedCalls);
    }

    [Fact]
    public void Dispose_OwnerFocusRouting_UsesActualOwnerWindow_AndNeverFallsBackToAnotherWindow()
    {
        // 1. Secondary window B owner routes restore focus specifically to window B's NSView.
        var adapterB = new FakeMacDocumentPreviewNativeAdapter();
        var hostB = new AwDocumentPreviewHost(
            "/mock/fkfinder-mac-occlusion/window-b.docx",
            isPdf: false,
            onKey: null,
            nativeAdapter: adapterB,
            ownerNativeViewProvider: () => OwnerWindowBView,
            isUiThread: () => true,
            uiDispatcher: static a => a());

        Assert.IsType<NativeViewHost>(hostB.BuildForTest());
        var viewB = Assert.Single(adapterB.CreateCalls).View;

        hostB.Dispose();

        Assert.Equal([(viewB, OwnerWindowBView)], adapterB.RestoreFocusCalls);
        var restoreIndex = adapterB.CallLog.IndexOf($"restore-focus:{viewB.ToInt64():X}:{OwnerWindowBView.ToInt64():X}");
        var clearIndex = adapterB.CallLog.IndexOf($"clear:{viewB.ToInt64():X}");
        var destroyIndex = adapterB.CallLog.IndexOf($"destroy:{viewB.ToInt64():X}");
        Assert.True(restoreIndex >= 0 && clearIndex > restoreIndex && destroyIndex > clearIndex);

        // 2. When no owner host handle is available, passes IntPtr.Zero (native view owner only; never another window).
        var adapterDetached = new FakeMacDocumentPreviewNativeAdapter();
        var hostDetached = new AwDocumentPreviewHost(
            "/mock/fkfinder-mac-occlusion/detached.docx",
            isPdf: false,
            onKey: null,
            nativeAdapter: adapterDetached,
            ownerNativeViewProvider: () => IntPtr.Zero,
            isUiThread: () => true,
            uiDispatcher: static a => a());

        Assert.IsType<NativeViewHost>(hostDetached.BuildForTest());
        var viewDetached = Assert.Single(adapterDetached.CreateCalls).View;

        hostDetached.Dispose();

        Assert.Equal([(viewDetached, IntPtr.Zero)], adapterDetached.RestoreFocusCalls);
        Assert.Single(adapterDetached.ClearCalls);
        Assert.Single(adapterDetached.DestroyCalls);

        // 3. Default owner resolution without mounted window also passes IntPtr.Zero (never global MainWindow).
        var adapterDefault = new FakeMacDocumentPreviewNativeAdapter();
        var hostDefault = new AwDocumentPreviewHost(
            "/mock/fkfinder-mac-occlusion/unmounted.docx",
            isPdf: false,
            onKey: null,
            nativeAdapter: adapterDefault,
            ownerNativeViewProvider: null,
            isUiThread: () => true,
            uiDispatcher: static a => a());

        Assert.IsType<NativeViewHost>(hostDefault.BuildForTest());
        var viewDefault = Assert.Single(adapterDefault.CreateCalls).View;

        hostDefault.Dispose();

        Assert.Equal([(viewDefault, IntPtr.Zero)], adapterDefault.RestoreFocusCalls);
    }
}
