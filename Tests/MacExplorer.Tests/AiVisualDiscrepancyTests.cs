using System;
using System.Collections.Generic;
using System.Reflection;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class AiVisualDiscrepancyTests
{
    private static Node InvokeBuild(global::AwAUI.UI.Component component)
    {
        var method = typeof(global::AwAUI.UI.Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Build method not found on {component.GetType().Name}.");
        return (Node)method.Invoke(component, null)!;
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

    private static FileSystemEntry MakeStrictFaceEntry(int clusterId, string name = "人物 1", int photoCount = 2)
        => new()
        {
            Name = name,
            FullPath = $"{VirtualPath.AiFacePrefix}{clusterId}",
            IsDirectory = true,
            IsVirtual = true,
            VirtualFolderType = "face",
            VirtualFolderKey = clusterId.ToString(),
            VirtualItemCount = photoCount
        };

    [Fact]
    public void FastFileListView_StandardGrid_KeepsVirtualCountDuringStrictFaceInlineRename_AndAlignsY()
    {
        var face = MakeStrictFaceEntry(clusterId: 7, name: "人物 1", photoCount: 2);
        var sentinel = new FileSystemEntry
        {
            Name = "风景",
            FullPath = $"{VirtualPath.AiPrefix}scene/landscape",
            IsDirectory = true,
            IsVirtual = true,
            VirtualFolderType = "scene",
            VirtualFolderKey = "landscape",
            VirtualItemCount = 5
        };
        var regularFile = new FileSystemEntry
        {
            Name = "notes.txt",
            FullPath = "/tmp/notes.txt",
            IsDirectory = false,
            IsVirtual = false
        };

        Assert.True(FastFileListView.IsStrictVirtualFaceEntry(face));
        Assert.True(FastFileListView.CanExplicitlyRenameEntry(face));
        Assert.False(FastFileListView.CanExplicitlyRenameEntry(sentinel));

        // Strict virtual face keeps count visible both before and during inline rename.
        Assert.True(FastFileListView.ShouldRenderStandardGridVirtualCount(face, isEditing: false));
        Assert.True(FastFileListView.ShouldRenderStandardGridVirtualCount(face, isEditing: true));

        // Virtual sentinel shows count when unedited, never enters editing, and hides if flagged editing.
        Assert.True(FastFileListView.ShouldRenderStandardGridVirtualCount(sentinel, isEditing: false));
        Assert.False(FastFileListView.ShouldRenderStandardGridVirtualCount(sentinel, isEditing: true));

        // Ordinary filesystem items are completely unaffected.
        Assert.False(FastFileListView.ShouldRenderStandardGridVirtualCount(regularFile, isEditing: false));
        Assert.False(FastFileListView.ShouldRenderStandardGridVirtualCount(regularFile, isEditing: true));

        // Count Y aligns 3px lower than previous +3f gap (6px below single-line name box) in both states.
        Assert.Equal(252f, FastFileListView.ComputeStandardGridVirtualCountY(231f, 15f));

        // BeginInlineRename on strict face builds the 22px Grid TextArea editor while count stays eligible.
        var list = new FastFileListView
        {
            Mode = ViewMode.Grid,
            GridLayout = GridLayoutMode.Standard,
            ThumbnailZoomSize = 56,
            Entries = [face, sentinel, regularFile]
        };

        list.BeginInlineRename(sentinel);
        Assert.False(list.IsRenaming);

        list.BeginInlineRename(face);
        Assert.True(list.IsRenaming);

        var tree = InvokeBuild(list);
        var editors = new List<TextArea>();
        FindAll(tree, editors);
        var editor = Assert.Single(editors);
        Assert.Contains("inline-rename-editor", editor.Class.Text ?? "");
        Assert.Contains("height:22px;", editor.Style.Text ?? "");
        Assert.True(FastFileListView.ShouldRenderStandardGridVirtualCount(face, isEditing: true));
    }

    [Fact]
    public void AiTextSearchChromeView_ScopedStylesAndIcons_MatchOriginalWithoutAlteringGlobalTags()
    {
        var css = AiTextSearchChromeView.Stylesheet;

        // Refresh button narrowed to 24x24 (matching Button.icon-action.small) so searchbox gains +4px.
        Assert.Contains(".btn.icon-btn.ai-text-chrome-refresh-btn", css);
        Assert.Contains("width: 24px;", css);
        Assert.Contains("height: 24px;", css);

        // Clear button 16x16 matching Button.search-clear-btn.
        Assert.Contains(".btn.icon-btn.ai-text-chrome-clear-btn", css);
        Assert.Contains("width: 16px;", css);
        Assert.Contains("height: 16px;", css);

        // Popular tags scoped to .ai-text-chrome-token-chip with SurfaceMuted fill + SurfaceElevated count bubble.
        Assert.Contains(".tag-chip.ai-text-chrome-token-chip {", css);
        Assert.Contains("height: 28px;", css);
        Assert.Contains("max-width: 280px;", css);
        Assert.Contains("margin: 0 6px 6px 0;", css);
        Assert.Contains("padding: 3px 4px 3px 10px;", css);
        Assert.Contains("gap: 8px;", css);
        Assert.Contains("background: var(--surface-muted);", css);
        Assert.Contains(".tag-chip.ai-text-chrome-token-chip .tag-count {", css);
        Assert.Contains("min-width: 24px;", css);
        Assert.Contains("min-height: 20px;", css);
        Assert.Contains("background: var(--surface-elevated);", css);
        Assert.Contains("color: var(--text-secondary);", css);
        Assert.Contains("font-size: var(--font-size-caption);", css);

        // Empty state uses scoped title/hint classes with original typography tokens.
        Assert.Contains(".ai-text-chrome-empty-title {", css);
        Assert.Contains("line-height: var(--line-height-body);", css);
        Assert.Contains(".ai-text-chrome-empty-hint {", css);
        Assert.Contains("line-height: var(--line-height-label);", css);

        // Global .tag-chip and .tag-count in ThemeStylesheet remain unaltered.
        Assert.Contains(".tag-chip {\n  display: inline-flex;", ThemeStylesheet.BaseCss);
        Assert.Contains("background: var(--sidebar-badge-bg);", ThemeStylesheet.BaseCss);

        // PathIcon helper produces tight-bounds sources distinct from 24x24 padded Create() sources.
        var searchPathIcon = FluentIcon.CreatePathIcon(AppIcons.Search, 16, "#4A505A");
        var searchPaddedIcon = FluentIcon.Create(AppIcons.Search, 16, "#4A505A");
        Assert.Equal(16f, searchPathIcon.Width);
        Assert.NotSame(searchPathIcon.Source, searchPaddedIcon.Source);

        var closePathIcon = FluentIcon.CreatePathIcon(AppIcons.Close, 16, "#1D1D1F");
        var closePaddedIcon = FluentIcon.Create(AppIcons.Close, 16, "#1D1D1F");
        Assert.Equal(16f, closePathIcon.Width);
        Assert.NotSame(closePathIcon.Source, closePaddedIcon.Source);

        var emptyPathIcon = FluentIcon.CreatePathIcon(AppIcons.FileText, 48, "#1D1D1F");
        var emptyPaddedIcon = FluentIcon.Create(AppIcons.FileText, 48, "#1D1D1F");
        Assert.Equal(48f, emptyPathIcon.Width);
        Assert.NotSame(emptyPathIcon.Source, emptyPaddedIcon.Source);
    }
}
