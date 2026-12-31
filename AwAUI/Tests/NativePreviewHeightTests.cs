using System;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services.Preview;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class NativePreviewHeightTests
{
    [Theory]
    [InlineData(".pdf")]
    [InlineData(".rtf")]
    [InlineData(".mp4")]
    public void NativePanelFitsItsViewportWhileStandaloneKeepsMinimum(string extension)
    {
        var name = "sample" + extension;
        var entry = new FileSystemEntry
        {
            Name = name, FullPath = "/synthetic/" + name, Extension = extension,
            LastModified = DateTime.UnixEpoch, IconKey = "file-generic"
        };
        var kind = extension switch
        {
            ".pdf" => InfoPanelNativePreviewKind.MacPdf,
            ".rtf" => InfoPanelNativePreviewKind.MacDocument,
            _ => InfoPanelNativePreviewKind.MacVideo
        };
        foreach (var host in new[] { PreviewHostKind.InfoPanel, PreviewHostKind.ColumnInline })
        {
            var request = new InfoPanelNativePreviewRequest(
                entry, entry.FullPath, extension, host, kind, false, false, false, false, 10, 900);
            if (kind == InfoPanelNativePreviewKind.MacVideo)
            {
                using var inline = new MacVideoNativePreviewHandle(request);
                using var standalone = new AwVideoPreviewHost(entry.FullPath);
                Assert.True(inline.HostComponent.FitPanelHeight);
                Assert.False(standalone.FitPanelHeight);
            }
            else
            {
                using var inline = new MacDocumentNativePreviewHandle(request);
                using var standalone = new AwDocumentPreviewHost(entry.FullPath, extension == ".pdf");
                Assert.True(inline.HostComponent.FitPanelHeight);
                Assert.False(standalone.FitPanelHeight);
            }
        }
    }
}
