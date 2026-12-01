using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace LiquidGlassAvaloniaUI
{
    internal static class LiquidGlassVisualRenderer
    {
        public static void Render(DrawingContext context, Visual visual, Rect clipRect, ISet<Visual>? excludedRoots, bool captureForeground = false)
        {
            if (clipRect.Width <= 0 || clipRect.Height <= 0)
                return;

            Rect targetClip = new(clipRect.Size);
            using (context.PushClip(targetClip))
            using (context.PushTransform(Matrix.CreateTranslation(-clipRect.Position.X, -clipRect.Position.Y)))
            {
                Render(context, visual, new Rect(visual.Bounds.Size), Matrix.Identity, clipRect, excludedRoots, captureForeground);
            }
        }

        private static void Render(
            DrawingContext context,
            Visual visual,
            Rect bounds,
            Matrix parentTransform,
            Rect clipRect,
            ISet<Visual>? excludedRoots,
            bool captureForeground)
        {
            if (excludedRoots is not null && excludedRoots.Contains(visual))
                return;

            if (captureForeground
                ? LiquidGlassBackdrop.GetIsExcludedFromForegroundCapture(visual)
                : LiquidGlassBackdrop.GetIsExcludedFromCapture(visual))
                return;

            if (!visual.IsVisible || visual.Opacity <= 0)
                return;

            Rect rect = new(bounds.Size);
            Matrix transform;

            if (visual.RenderTransform?.Value is { } rt)
            {
                Point origin = visual.RenderTransformOrigin.ToPixels(visual.Bounds.Size);
                Matrix offset = Matrix.CreateTranslation(origin);
                transform = -offset * rt * offset * Matrix.CreateTranslation(bounds.Position);
            }
            else
            {
                transform = Matrix.CreateTranslation(bounds.Position);
            }

            Matrix totalTransform = transform * parentTransform;
            Matrix mirror = visual.HasMirrorTransform ? new Matrix(-1.0, 0.0, 0.0, 1.0, rect.Width, 0) : Matrix.Identity;
            totalTransform = mirror * totalTransform;
            Rect visualBounds = rect.TransformToAABB(totalTransform);

            // Keep the requested snapshot region in root coordinates. A clipped ancestor
            // can only narrow it, even when that ancestor fills the entire window.
            if (visual.ClipToBounds)
            {
                clipRect = clipRect.Intersect(visualBounds);
                if (clipRect.Width <= 0 || clipRect.Height <= 0)
                    return;
            }

            using (context.PushTransform(transform))
            using (visual.HasMirrorTransform
                ? context.PushTransform(mirror)
                : default(DrawingContext.PushedState?))
            using (context.PushOpacity(visual.Opacity))
            using (PushClipToBounds(context, visual, rect))
            using (visual.Clip is { } clip ? context.PushGeometryClip(clip) : default(DrawingContext.PushedState?))
            using (visual.OpacityMask is { } opacityMask ? context.PushOpacityMask(opacityMask, rect) : default(DrawingContext.PushedState?))
            {
                if (visualBounds.Intersects(clipRect))
                    visual.Render(context);

                foreach (Visual child in GetOrderedChildren(visual))
                {
                    Render(context, child, child.Bounds, totalTransform, clipRect, excludedRoots, captureForeground);
                }
            }
        }

        private static DrawingContext.PushedState? PushClipToBounds(DrawingContext context, Visual visual, Rect rect)
        {
            if (!visual.ClipToBounds)
                return default;

            // In Avalonia 12.0.4 Border implements the renderer's rounded clip contract.
            if (visual is Border border && border.ClipToBoundsRadius != default)
                return context.PushClip(new RoundedRect(rect, border.ClipToBoundsRadius));

            return context.PushClip(rect);
        }

        private static IEnumerable<Visual> GetOrderedChildren(Visual visual)
        {
            IEnumerable<Visual> children = visual.GetVisualChildren();
            int? firstZIndex = null;
            foreach (Visual? child in children)
            {
                if (firstZIndex is null)
                    firstZIndex = child.ZIndex;
                else if (child.ZIndex != firstZIndex.Value)
                    return children.OrderBy(x => x.ZIndex);
            }
            // The common case already has painting order. Don't allocate a list
            // for every node on every capture; stable OrderBy is only needed for ZIndex.
            return children;
        }
    }
}
