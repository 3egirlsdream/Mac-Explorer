using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class AiFaceInlineRenameControlsParityTests
{
    private static FileSystemEntry MakeOrdinaryEntry(string fullPath, bool isDirectory = false)
    {
        var name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return new FileSystemEntry
        {
            Name = name,
            FullPath = fullPath,
            IsDirectory = isDirectory,
            Extension = isDirectory ? string.Empty : Path.GetExtension(name)
        };
    }

    private static FileSystemEntry MakeFaceEntry(int clusterId, string name = "未命名") => new()
    {
        FullPath = $"{VirtualPath.AiFacePrefix}{clusterId}",
        Name = name,
        IsDirectory = true,
        IconKey = "ai-face",
        IsVirtual = true,
        VirtualFolderType = "face",
        VirtualFolderKey = clusterId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        VirtualItemCount = 7
    };

    private static FileSystemEntry MakeVirtualEntry(
        string fullPath,
        string name,
        string? virtualType,
        string? virtualKey,
        bool isDirectory = true) => new()
    {
        FullPath = fullPath,
        Name = name,
        IsDirectory = isDirectory,
        IconKey = string.IsNullOrEmpty(virtualType) ? "folder" : $"ai-{virtualType}",
        IsVirtual = true,
        VirtualFolderType = virtualType,
        VirtualFolderKey = virtualKey,
        VirtualItemCount = 3
    };

    private static MillerColumnState MakeColumn(
        int index,
        string directoryPath,
        IReadOnlyList<FileSystemEntry> entries) => new()
    {
        Index = index,
        DirectoryPath = directoryPath,
        RawEntries = entries,
        Entries = entries
    };

    private static Node InvokeBuild(global::AwAUI.UI.Component component)
    {
        var method = typeof(global::AwAUI.UI.Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Build method not found on {component.GetType().Name}.");
        return (Node)method.Invoke(component, null)!;
    }

    private static object? GetField(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}.");
        return field.GetValue(target);
    }

    private static void InvokePrivateVoid(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Method '{methodName}' not found on {target.GetType().Name}.");
        method.Invoke(target, args);
    }

    private static void FindAll<T>(Node? node, List<T> results) where T : Node
    {
        if (node == null) return;
        if (node is T match) results.Add(match);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                FindAll(child, results);
        }
    }

    private static void SetEventField(object evt, string name, object? value)
    {
        var type = evt.GetType();
        var prop = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.CanWrite == true)
        {
            prop.SetValue(evt, value);
            return;
        }
        var backing = type.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (backing != null)
        {
            backing.SetValue(evt, value);
            return;
        }
        var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (field != null)
        {
            field.SetValue(evt, value);
            return;
        }
        throw new InvalidOperationException($"Cannot set '{name}' on {type.Name}.");
    }

    private static Element MakeOffsetTarget(Rect rect)
    {
        var el = new Element("div");
        var backing = typeof(Element).GetField("<BoundingRect>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BoundingRect backing field not found on Element.");
        backing.SetValue(el, rect);
        return el;
    }

    private static PointerEvent MakePointerEvent(
        Point windowPos,
        Element? currentTarget = null,
        PointerButtons button = PointerButtons.Left,
        KeyModifiers modifiers = KeyModifiers.None,
        int clickCount = 1,
        string type = "pointerdown")
    {
        var evt = new PointerEvent(type);
        SetEventField(evt, "Position", windowPos);
        SetEventField(evt, "Button", button);
        SetEventField(evt, "Modifiers", modifiers);
        SetEventField(evt, "ClickCount", clickCount);
        if (currentTarget != null)
            SetEventField(evt, "CurrentTarget", currentTarget);
        return evt;
    }

    private static KeyEvent MakeKeyEvent(string key, KeyModifiers modifiers = KeyModifiers.None)
    {
        var evt = new KeyEvent("keydown");
        SetEventField(evt, "Key", key);
        SetEventField(evt, "Modifiers", modifiers);
        return evt;
    }

    private static void FireInput(Input editor, string value)
    {
        var handler = editor.OnInput ?? throw new InvalidOperationException("Input.OnInput is null.");
        var eventType = handler.GetType().GetMethod("Invoke")!.GetParameters()[0].ParameterType;
        var evt = RuntimeHelpers.GetUninitializedObject(eventType);
        SetEventField(evt, "Value", value);
        handler.DynamicInvoke(evt);
    }

    private static void FireBlur(Input editor)
    {
        var handler = editor.OnBlur ?? throw new InvalidOperationException("Input.OnBlur is null.");
        var eventType = handler.GetType().GetMethod("Invoke")!.GetParameters()[0].ParameterType;
        var evt = RuntimeHelpers.GetUninitializedObject(eventType);
        handler.DynamicInvoke(evt);
    }

    [Fact]
    public void StrictFaceIdentityPredicate_AllowsOrdinaryAndStrictFace_DeniesNonFaceAndMalformedSentinels()
    {
        var ordinaryFile = MakeOrdinaryEntry("/tmp/photo.jpg");
        var ordinaryDir = MakeOrdinaryEntry("/tmp/Folder", isDirectory: true);
        var validFace = MakeFaceEntry(42, "Dr. Alice");

        Assert.True(FastFileListView.CanExplicitlyRenameEntry(ordinaryFile));
        Assert.True(FastFileListView.CanExplicitlyRenameEntry(ordinaryDir));
        Assert.False(FastFileListView.IsStrictVirtualFaceEntry(ordinaryFile));
        Assert.True(FastFileListView.IsStrictVirtualFaceEntry(validFace));
        Assert.True(FastFileListView.CanExplicitlyRenameEntry(validFace));

        var deniedCases = new[]
        {
            MakeVirtualEntry($"{VirtualPath.AiScenePrefix}beach", "beach", "scene", "scene:beach"),
            MakeVirtualEntry($"{VirtualPath.AiObjectPrefix}dog", "dog", "object", "object:dog"),
            MakeVirtualEntry($"{VirtualPath.AiLocationPrefix}tokyo", "tokyo", "location", "location:tokyo"),
            MakeVirtualEntry($"{VirtualPath.AiDatePrefix}2025-05", "2025-05", "date", "date:2025-05"),
            MakeVirtualEntry($"{VirtualPath.ArchivePrefix}/tmp/a.zip#inner", "inner", "archive", "inner"),
            MakeVirtualEntry(VirtualPath.AiPeople, "人物", "face", "people"),
            MakeVirtualEntry($"{VirtualPath.AiFacePrefix}42", "WrongCaseType", "FACE", "42"),
            MakeVirtualEntry($"{VirtualPath.AiFacePrefix}42", "MismatchKey", "face", "43"),
            MakeVirtualEntry($"{VirtualPath.AiFacePrefix}042", "LeadingZeroPath", "face", "042"),
            MakeVirtualEntry($"{VirtualPath.AiFacePrefix}42", "LeadingZeroKey", "face", "042"),
            MakeVirtualEntry($"{VirtualPath.AiFacePrefix}-1", "NegativeKey", "face", "-1"),
            MakeVirtualEntry($"{VirtualPath.AiFacePrefix}42/", "TrailingSlash", "face", "42"),
            MakeVirtualEntry("/tmp/spoofed-real-file.txt", "SpoofedPath", "face", "42", isDirectory: false),
            MakeVirtualEntry($"{VirtualPath.AiFacePrefix}42", "NullType", null, "42"),
            MakeVirtualEntry($"{VirtualPath.AiFacePrefix}42", "EmptyKey", "face", "")
        };

        foreach (var denied in deniedCases)
        {
            Assert.False(FastFileListView.IsStrictVirtualFaceEntry(denied), $"Should deny strict face for {denied.Name}");
            Assert.False(FastFileListView.CanExplicitlyRenameEntry(denied), $"Should deny explicit rename for {denied.Name}");
        }
    }

    [Theory]
    [InlineData(ViewMode.Grid)]
    [InlineData(ViewMode.List)]
    public void FastFileListView_ExplicitBeginAndPendingFaceRename_OpensInlineEditorAndCommitsCallback(ViewMode mode)
    {
        var face = MakeFaceEntry(17, "Dr. Alice");
        (FileSystemEntry Entry, string NewName)? committed = null;
        var cancelled = false;

        var view = new FastFileListView
        {
            Mode = mode,
            Entries = [face],
            OnRenameCommitted = (e, name) => committed = (e, name),
            OnRenameCancelled = () => cancelled = true
        };

        // 1. Explicit BeginInlineRename opens inline editor (TextArea in Grid, Input in List)
        view.BeginInlineRename(face);
        Assert.True(view.IsRenaming);

        var tree = InvokeBuild(view);
        var inputs = new List<Input>();
        FindAll(tree, inputs);
        var editor = Assert.Single(inputs);
        if (mode == ViewMode.Grid)
            Assert.IsType<TextArea>(editor);
        else
            Assert.IsType<Input>(editor);
        Assert.Equal("Dr. Alice", editor.Value);
        Assert.Equal($"fast-rename-input:{face.FullPath}", editor.Key);

        // Enter commits edited trimmed name through OnRenameCommitted without native IO
        FireInput(editor, "  Alice Chen  ");
        editor.OnKeyDown!.Invoke(MakeKeyEvent("Enter"));

        Assert.False(view.IsRenaming);
        Assert.False(cancelled);
        Assert.NotNull(committed);
        Assert.Same(face, committed!.Value.Entry);
        Assert.Equal("Alice Chen", committed.Value.NewName);

        // 2. Declarative PendingRenamePath opens inline editor and Escape cancels
        committed = null;
        view.PendingRenamePath = face.FullPath;
        var pendingTree = InvokeBuild(view);
        var pendingInputs = new List<Input>();
        FindAll(pendingTree, pendingInputs);
        var pendingEditor = Assert.Single(pendingInputs);
        Assert.Equal("Dr. Alice", pendingEditor.Value);

        pendingEditor.OnKeyDown!.Invoke(MakeKeyEvent("Escape"));
        Assert.False(view.IsRenaming);
        Assert.True(cancelled);
        Assert.Null(committed);

        // 3. Blur commits edited draft
        view.PendingRenamePath = null;
        InvokeBuild(view);
        view.BeginInlineRename(face);
        var blurTree = InvokeBuild(view);
        var blurInputs = new List<Input>();
        FindAll(blurTree, blurInputs);
        var blurEditor = Assert.Single(blurInputs);
        FireInput(blurEditor, "Alice Blur");
        FireBlur(blurEditor);

        Assert.False(view.IsRenaming);
        Assert.NotNull(committed);
        Assert.Same(face, committed!.Value.Entry);
        Assert.Equal("Alice Blur", committed.Value.NewName);
    }

    [Fact]
    public void FastFileListView_ExplicitF2_AllowsStrictFace_AndRespectsOwnerPaneFlags()
    {
        var face = MakeFaceEntry(5, "Person 5");
        var view = new FastFileListView
        {
            Mode = ViewMode.Grid,
            Entries = [face],
            SelectedPath = face.FullPath,
            SelectedPaths = [face.FullPath]
        };

        // BrowseOnly blocks F2, BeginInlineRename, and PendingRenamePath
        view.IsBrowseOnly = true;
        InvokePrivateVoid(view, "HandleKeyDown", MakeKeyEvent("F2"));
        Assert.False(view.IsRenaming);
        view.BeginInlineRename(face);
        Assert.False(view.IsRenaming);
        view.PendingRenamePath = face.FullPath;
        Assert.Empty(CollectInputs(InvokeBuild(view)));

        // ArchiveView blocks F2, BeginInlineRename, and PendingRenamePath
        view.IsBrowseOnly = false;
        view.IsArchiveView = true;
        view.PendingRenamePath = null;
        InvokeBuild(view);
        InvokePrivateVoid(view, "HandleKeyDown", MakeKeyEvent("F2"));
        Assert.False(view.IsRenaming);
        view.BeginInlineRename(face);
        Assert.False(view.IsRenaming);
        view.PendingRenamePath = face.FullPath;
        Assert.Empty(CollectInputs(InvokeBuild(view)));

        // Writable pane allows F2 on strict face entry
        view.IsArchiveView = false;
        view.PendingRenamePath = null;
        InvokeBuild(view);
        InvokePrivateVoid(view, "HandleKeyDown", MakeKeyEvent("F2"));
        Assert.True(view.IsRenaming);
        var editor = Assert.Single(CollectInputs(InvokeBuild(view)));
        Assert.Equal("Person 5", editor.Value);
    }

    [Fact]
    public void FastFileListView_NonFaceAndInvalidSentinels_AreDeniedAcrossAllExplicitPaths()
    {
        var scene = MakeVirtualEntry($"{VirtualPath.AiScenePrefix}mountain", "Mountain", "scene", "scene:mountain");
        var invalidSentinel = MakeVirtualEntry($"{VirtualPath.AiFacePrefix}99", "Spoofed", "face", "100");
        var trailingSlash = MakeVirtualEntry($"{VirtualPath.AiFacePrefix}12/", "Trailing", "face", "12");
        var onRenameCalls = 0;

        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [scene, invalidSentinel, trailingSlash],
            OnRename = _ => onRenameCalls++
        };

        foreach (var denied in view.Entries)
        {
            view.BeginInlineRename(denied);
            Assert.False(view.IsRenaming);
            Assert.Empty(CollectInputs(InvokeBuild(view)));

            view.PendingRenamePath = denied.FullPath;
            Assert.Empty(CollectInputs(InvokeBuild(view)));
            Assert.False(view.IsRenaming);

            view.SelectedPath = denied.FullPath;
            view.SelectedPaths = [denied.FullPath];
            InvokePrivateVoid(view, "HandleKeyDown", MakeKeyEvent("F2"));
            Assert.False(view.IsRenaming);
        }

        Assert.Equal(0, onRenameCalls);
    }

    [Fact]
    public void FastFileListView_SlowClick_RemainsBlockedForVirtualFace_WhileOrdinaryEntrySchedules()
    {
        var face = MakeFaceEntry(8, "Person 8");
        var ordinary = MakeOrdinaryEntry("/tmp/ordinary.txt");
        var surface = MakeOffsetTarget(new Rect(0, 0, 800, 500));

        // 1. Strict virtual face entry must NEVER schedule slow click rename
        var faceView = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [face],
            SelectedPath = face.FullPath,
            SelectedPaths = [face.FullPath]
        };
        InvokePrivateVoid(faceView, "EnsureLayout", 800f);
        InvokePrivateVoid(faceView, "HandlePointerDown", MakePointerEvent(new Point(80f, 15f), surface));
        Assert.Null(GetField(faceView, "_slowRenameCts"));
        Assert.False(faceView.IsRenaming);

        InvokePrivateVoid(faceView, "ScheduleSlowRename", face);
        Assert.Null(GetField(faceView, "_slowRenameCts"));
        Assert.False(faceView.IsRenaming);

        // 2. Ordinary entry still schedules slow click rename
        var ordinaryView = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [ordinary],
            SelectedPath = ordinary.FullPath,
            SelectedPaths = [ordinary.FullPath]
        };
        InvokePrivateVoid(ordinaryView, "EnsureLayout", 800f);
        InvokePrivateVoid(ordinaryView, "HandlePointerDown", MakePointerEvent(new Point(80f, 15f), surface));
        Assert.NotNull(GetField(ordinaryView, "_slowRenameCts"));
        InvokePrivateVoid(ordinaryView, "CancelSlowRename");
    }

    [Fact]
    public void FastFileListView_StaleFaceIdentity_DoesNotCommitOrKeepEditorOpen()
    {
        var face = MakeFaceEntry(3, "Original Face");
        var staleReplacement = MakeVirtualEntry(face.FullPath, "Stale Face", "face", "999");
        var committed = false;
        var cancelled = false;

        var view = new FastFileListView
        {
            Mode = ViewMode.Grid,
            Entries = [face],
            OnRenameCommitted = (_, _) => committed = true,
            OnRenameCancelled = () => cancelled = true
        };

        view.BeginInlineRename(face);
        var editor = Assert.Single(CollectInputs(InvokeBuild(view)));
        FireInput(editor, "Renamed Face");

        // Replace entry with stale key before committing: CommitInlineRename must reject it
        view.Entries = [staleReplacement];
        editor.OnKeyDown!.Invoke(MakeKeyEvent("Enter"));

        Assert.False(committed);
        Assert.True(cancelled);
        Assert.False(view.IsRenaming);
        Assert.Empty(CollectInputs(InvokeBuild(view)));
    }

    [Fact]
    public void MillerColumnsView_ExplicitBeginPendingF2AndMacEnter_AllowsStrictFace_DeniesNonFaceAndInvalidSentinel()
    {
        var face = MakeFaceEntry(21, "Dr. Bob");
        var scene = MakeVirtualEntry($"{VirtualPath.AiScenePrefix}forest", "Forest", "scene", "scene:forest");
        var invalidSentinel = MakeVirtualEntry($"{VirtualPath.AiFacePrefix}22", "BadFace", "face", "022");
        var col = MakeColumn(0, VirtualPath.AiPeople, [face, scene, invalidSentinel]);

        (FileSystemEntry Entry, string NewName)? committed = null;
        var cancelled = false;
        var opened = new List<FileSystemEntry>();

        var view = new MillerColumnsView
        {
            Columns = [col],
            ActiveColumnIndex = 0,
            SelectedEntry = face,
            SelectedPaths = new HashSet<string>(StringComparer.Ordinal) { face.FullPath },
            OnRenameCommitted = (e, name) => committed = (e, name),
            OnRenameCancelled = () => cancelled = true,
            OnOpenEntry = (_, e) => opened.Add(e)
        };

        InvokeBuild(view);

        // 1. Explicit BeginInlineRename opens column inline editor and Enter commits
        view.BeginInlineRename(0, face);
        Assert.True(view.IsRenaming);
        var editor = Assert.Single(CollectInputs(InvokeBuild(view)));
        Assert.Equal("Dr. Bob", editor.Value);
        Assert.Equal($"miller-rename-input:0:{face.FullPath}", editor.Key);

        FireInput(editor, "  Bob Lin  ");
        editor.OnKeyDown!.Invoke(MakeKeyEvent("Enter"));
        Assert.False(view.IsRenaming);
        Assert.NotNull(committed);
        Assert.Same(face, committed!.Value.Entry);
        Assert.Equal("Bob Lin", committed.Value.NewName);

        // 2. Declarative PendingRenamePath opens inline editor and Escape cancels
        committed = null;
        view.PendingRenamePath = face.FullPath;
        var pendingEditor = Assert.Single(CollectInputs(InvokeBuild(view)));
        Assert.Equal("Dr. Bob", pendingEditor.Value);
        pendingEditor.OnKeyDown!.Invoke(MakeKeyEvent("Escape"));
        Assert.False(view.IsRenaming);
        Assert.True(cancelled);
        Assert.Null(committed);

        // 2b. Blur commits edited draft on strict face entry
        view.PendingRenamePath = null;
        InvokeBuild(view);
        view.BeginInlineRename(0, face);
        var blurEditor = Assert.Single(CollectInputs(InvokeBuild(view)));
        FireInput(blurEditor, "Bob Blur");
        FireBlur(blurEditor);
        Assert.False(view.IsRenaming);
        Assert.NotNull(committed);
        Assert.Same(face, committed!.Value.Entry);
        Assert.Equal("Bob Blur", committed.Value.NewName);

        // 3. Trailing-slash sentinel PendingRenamePath must NOT normalize into valid face entry
        view.PendingRenamePath = $"{face.FullPath}/";
        Assert.Empty(CollectInputs(InvokeBuild(view)));
        Assert.False(view.IsRenaming);

        // 4. Non-face & invalid sentinel denied via BeginInlineRename, PendingRenamePath, and F2
        view.PendingRenamePath = null;
        InvokeBuild(view);
        var lastColumns = (IList)GetField(view, "_lastColumns")!;

        foreach (var denied in new[] { scene, invalidSentinel })
        {
            view.BeginInlineRename(0, denied);
            Assert.False(view.IsRenaming);

            view.PendingRenamePath = denied.FullPath;
            Assert.Empty(CollectInputs(InvokeBuild(view)));
            Assert.False(view.IsRenaming);

            view.PendingRenamePath = null;
            view.SelectedEntry = denied;
            view.SelectedPaths = new HashSet<string>(StringComparer.Ordinal) { denied.FullPath };
            InvokeBuild(view);
            lastColumns = (IList)GetField(view, "_lastColumns")!;
            InvokePrivateVoid(view, "HandleColumnKeyDown", MakeKeyEvent("F2"), 0, lastColumns[0]);
            Assert.False(view.IsRenaming);

            // Enter on non-face virtual must open, never start rename
            opened.Clear();
            InvokePrivateVoid(view, "HandleColumnKeyDown", MakeKeyEvent("Enter"), 0, lastColumns[0]);
            Assert.False(view.IsRenaming);
            Assert.Single(opened);
            Assert.Same(denied, opened[0]);
        }

        // 5. Explicit F2 (and macOS Enter) on strict face opens inline rename
        view.SelectedEntry = face;
        view.SelectedPaths = new HashSet<string>(StringComparer.Ordinal) { face.FullPath };
        InvokeBuild(view);
        lastColumns = (IList)GetField(view, "_lastColumns")!;

        InvokePrivateVoid(view, "HandleColumnKeyDown", MakeKeyEvent("F2"), 0, lastColumns[0]);
        Assert.True(view.IsRenaming);
        view.CancelInlineRename();

        opened.Clear();
        InvokePrivateVoid(view, "HandleColumnKeyDown", MakeKeyEvent("Enter"), 0, lastColumns[0]);
        if (OperatingSystem.IsMacOS())
        {
            Assert.True(view.IsRenaming);
            Assert.Empty(opened);
            view.CancelInlineRename();
        }
        else
        {
            Assert.False(view.IsRenaming);
            Assert.Single(opened);
        }

        // 6. Owner pane flags block explicit face rename
        foreach (var flagSetter in new Action<MillerColumnsView>[]
        {
            v => v.IsBrowseOnly = true,
            v => v.IsReadOnly = true,
            v => v.IsArchiveView = true
        })
        {
            view.IsBrowseOnly = false;
            view.IsReadOnly = false;
            view.IsArchiveView = false;
            flagSetter(view);
            InvokeBuild(view);
            lastColumns = (IList)GetField(view, "_lastColumns")!;

            view.BeginInlineRename(0, face);
            Assert.False(view.IsRenaming);
            InvokePrivateVoid(view, "HandleColumnKeyDown", MakeKeyEvent("F2"), 0, lastColumns[0]);
            Assert.False(view.IsRenaming);
        }
    }

    [Fact]
    public void MillerColumnsView_SlowClick_RemainsBlockedForVirtualFace_WhileOrdinaryEntrySchedules()
    {
        var face = MakeFaceEntry(31, "Person 31");
        var ordinary = MakeOrdinaryEntry("/tmp/doc.txt");
        var surface = MakeOffsetTarget(new Rect(0, 0, 240, 400));

        // 1. Strict virtual face entry must NEVER schedule slow click rename in Miller columns
        var faceView = new MillerColumnsView
        {
            Columns = [MakeColumn(0, VirtualPath.AiPeople, [face])],
            ActiveColumnIndex = 0,
            SelectedEntry = face,
            SelectedPaths = new HashSet<string>(StringComparer.Ordinal) { face.FullPath }
        };
        InvokeBuild(faceView);
        var faceCols = (IList)GetField(faceView, "_lastColumns")!;
        InvokePrivateVoid(faceView, "HandleColumnPointerDown", MakePointerEvent(new Point(80f, 18f), surface), 0, faceCols[0], 0f);
        Assert.Null(GetField(faceView, "_slowRenameCts"));
        Assert.False(faceView.IsRenaming);

        InvokePrivateVoid(faceView, "ScheduleSlowRename", 0, face, VirtualPath.AiPeople);
        Assert.Null(GetField(faceView, "_slowRenameCts"));
        Assert.False(faceView.IsRenaming);

        // 2. Ordinary entry still schedules slow click rename
        var ordinaryView = new MillerColumnsView
        {
            Columns = [MakeColumn(0, "/tmp", [ordinary])],
            ActiveColumnIndex = 0,
            SelectedEntry = ordinary,
            SelectedPaths = new HashSet<string>(StringComparer.Ordinal) { ordinary.FullPath }
        };
        InvokeBuild(ordinaryView);
        var ordinaryCols = (IList)GetField(ordinaryView, "_lastColumns")!;
        InvokePrivateVoid(ordinaryView, "HandleColumnPointerDown", MakePointerEvent(new Point(80f, 18f), surface), 0, ordinaryCols[0], 0f);
        Assert.NotNull(GetField(ordinaryView, "_slowRenameCts"));
        InvokePrivateVoid(ordinaryView, "CancelPendingSlowRename");
    }

    [Fact]
    public void MillerColumnsView_StaleFaceIdentity_CancelsEditorAndPreventsCommit()
    {
        var face = MakeFaceEntry(55, "Person 55");
        var staleReplacement = MakeVirtualEntry(face.FullPath, "Corrupted", "face", "999");
        var committed = false;
        var cancelled = false;

        var view = new MillerColumnsView
        {
            Columns = [MakeColumn(0, VirtualPath.AiPeople, [face])],
            ActiveColumnIndex = 0,
            SelectedEntry = face,
            OnRenameCommitted = (_, _) => committed = true,
            OnRenameCancelled = () => cancelled = true
        };

        InvokeBuild(view);
        view.BeginInlineRename(0, face);
        var editor = Assert.Single(CollectInputs(InvokeBuild(view)));
        FireInput(editor, "Updated Name");

        // Replace column item with mismatched virtual key and rebuild
        view.Columns = [MakeColumn(0, VirtualPath.AiPeople, [staleReplacement])];
        Assert.Empty(CollectInputs(InvokeBuild(view)));
        Assert.False(view.IsRenaming);
        Assert.True(cancelled);
        Assert.False(committed);
    }

    private static List<Input> CollectInputs(Node node)
    {
        var list = new List<Input>();
        FindAll(node, list);
        return list;
    }
}
