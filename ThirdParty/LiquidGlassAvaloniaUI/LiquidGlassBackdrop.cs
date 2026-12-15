using System;
using Avalonia;
using Avalonia.VisualTree;

namespace LiquidGlassAvaloniaUI
{
    public sealed class LiquidGlassBackdrop
    {
        private LiquidGlassBackdrop()
        {
        }

        public static readonly AttachedProperty<bool> IsExcludedFromCaptureProperty =
            AvaloniaProperty.RegisterAttached<LiquidGlassBackdrop, Visual, bool>(
                "IsExcludedFromCapture",
                false);

        // Popup contents must not feed back into another popup's foreground snapshot.
        public static readonly AttachedProperty<bool> IsExcludedFromForegroundCaptureProperty =
            AvaloniaProperty.RegisterAttached<LiquidGlassBackdrop, Visual, bool>("IsExcludedFromForegroundCapture");

        public static bool GetIsExcludedFromForegroundCapture(Visual visual) =>
            visual.GetValue(IsExcludedFromForegroundCaptureProperty);

        public static void SetIsExcludedFromForegroundCapture(Visual visual, bool value) =>
            visual.SetValue(IsExcludedFromForegroundCaptureProperty, value);

        public static bool GetIsExcludedFromCapture(Visual visual)
        {
            if (visual is null)
                throw new ArgumentNullException(nameof(visual));

            return visual.GetValue(IsExcludedFromCaptureProperty);
        }

        public static void SetIsExcludedFromCapture(Visual visual, bool value)
        {
            if (visual is null)
                throw new ArgumentNullException(nameof(visual));

            visual.SetValue(IsExcludedFromCaptureProperty, value);
        }

        /// <summary>
        /// Suppresses SceneInvalidated-driven non-foreground backdrop recaptures while an excluded
        /// subtree (such as the file list) runs a frame-by-frame animation.
        /// Layout, theme, and scaling changes on glass surfaces still recapture immediately via EnsureSnapshot.
        /// </summary>
        public static IDisposable? BeginExcludedSceneSuppression(Visual? source)
            => LiquidGlassBackdropProvider.BeginExcludedSceneSuppression(source);

        /// <summary>
        /// Requests purging unlocked Skia GPU resources on the next GPU render pass.
        /// When <paramref name="scratchOnly"/> is true, keeps glyph atlases and cached textures warm.
        /// </summary>
        public static void RequestGpuCachePurge(bool scratchOnly = false)
            => LiquidGlassDrawOperation.RequestGpuCachePurge(scratchOnly);

        /// <summary>
        /// Releases idle scratch capture bitmaps while keeping active backdrop snapshots intact.
        /// </summary>
        public static void TrimIdleResources()
            => LiquidGlassBackdropProvider.TrimIdleResources();
    }
}
