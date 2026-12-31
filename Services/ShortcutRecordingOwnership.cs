using System;
using System.Runtime.CompilerServices;
using MacExplorer.Services;

namespace MacExplorer.AwAUI.Services;

internal interface IShortcutRecordingOwner
{
    bool AllowsKeyCapture(global::AwAUI.UI.Window? sourceWindow);
}

internal static class ShortcutRecordingOwnership
{
    private sealed class OwnerEntry(IShortcutRecordingOwner owner, object token)
    {
        public IShortcutRecordingOwner Owner { get; } = owner;
        public object Token { get; } = token;
    }

    private sealed class StartState
    {
        public int Depth;
    }

    private static readonly ConditionalWeakTable<IShortcutService, OwnerEntry> Entries = new();
    private static readonly ConditionalWeakTable<IShortcutService, StartState> Starts = new();
    private static readonly object Gate = new();

    public static object Register(IShortcutService service, IShortcutRecordingOwner owner)
    {
        var token = new object();
        lock (Gate)
        {
            Entries.Remove(service);
            Entries.Add(service, new OwnerEntry(owner, token));
        }
        return token;
    }

    public static void Unregister(IShortcutService service, IShortcutRecordingOwner owner, object? token)
    {
        if (token == null) return;
        lock (Gate)
        {
            if (Entries.TryGetValue(service, out var entry)
                && ReferenceEquals(entry.Owner, owner)
                && ReferenceEquals(entry.Token, token))
            {
                Entries.Remove(service);
            }
        }
    }

    public static bool IsOwner(IShortcutService service, IShortcutRecordingOwner owner, object? token)
    {
        if (token == null) return false;
        lock (Gate)
        {
            return Entries.TryGetValue(service, out var entry)
                && ReferenceEquals(entry.Owner, owner)
                && ReferenceEquals(entry.Token, token);
        }
    }

    public static bool IsStarting(IShortcutService service)
    {
        lock (Gate)
            return Starts.TryGetValue(service, out var state) && state.Depth > 0;
    }

    public static void BeginStart(IShortcutService service)
    {
        lock (Gate)
        {
            if (Starts.TryGetValue(service, out var state))
                state.Depth++;
            else
                Starts.Add(service, new StartState { Depth = 1 });
        }
    }

    public static void EndStart(IShortcutService service)
    {
        lock (Gate)
        {
            if (Starts.TryGetValue(service, out var state) && state.Depth > 0)
                state.Depth--;
        }
    }

    public static bool AllowsCapture(IShortcutService service, global::AwAUI.UI.Window? sourceWindow)
    {
        IShortcutRecordingOwner owner;
        lock (Gate)
        {
            if (!Entries.TryGetValue(service, out var entry)) return true;
            owner = entry.Owner;
        }
        return owner.AllowsKeyCapture(sourceWindow);
    }
}
