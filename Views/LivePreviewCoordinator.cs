using System;
using System.Threading;
using System.Threading.Tasks;

namespace MacExplorer.Views;

internal interface ILivePreviewWorkspace
{
    bool CanActivateLivePreview { get; }
    object? LivePreviewIdentity => null;
    Task SetLivePreviewStateAsync(bool enabled, long activationGeneration);
}

internal sealed class LivePreviewCoordinator : IAsyncDisposable
{
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private readonly Func<ILivePreviewWorkspace, bool> _isStillActive;
    private ILivePreviewWorkspace? _current;
    private object? _currentIdentity;
    private long _activationGeneration;
    private bool _disposed;
    private ILivePreviewWorkspace? _requested;
    private object? _requestedIdentity;
    private Task _activationTask = Task.CompletedTask;

    internal LivePreviewCoordinator(Func<ILivePreviewWorkspace, bool> isStillActive)
    {
        _isStillActive = isStillActive;
    }

    internal long ActivationGeneration => Volatile.Read(ref _activationGeneration);
    internal ILivePreviewWorkspace? Current => _current;

    public Task ActivateAsync(ILivePreviewWorkspace? nextWorkspace)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var nextIdentity = nextWorkspace?.LivePreviewIdentity;
        if (ReferenceEquals(_requested, nextWorkspace)
            && ReferenceEquals(_requestedIdentity, nextIdentity)
            && !_activationTask.IsCompleted)
            return _activationTask;
        if (ReferenceEquals(_current, nextWorkspace)
            && ReferenceEquals(_currentIdentity, nextIdentity)
            && nextWorkspace?.CanActivateLivePreview == true
            && _isStillActive(nextWorkspace))
            return Task.CompletedTask;
        var generation = Interlocked.Increment(ref _activationGeneration);
        _requested = nextWorkspace;
        _requestedIdentity = nextIdentity;
        return _activationTask = ActivateCoreAsync(nextWorkspace, nextIdentity, generation);
    }

    private async Task ActivateCoreAsync(ILivePreviewWorkspace? nextWorkspace, object? nextIdentity, long generation)
    {
        await _switchGate.WaitAsync();
        try
        {
            if (_current != null)
            {
                var oldWorkspace = _current;
                _current = null;
                _currentIdentity = null;
                await oldWorkspace.SetLivePreviewStateAsync(false, generation);
            }

            if (generation != ActivationGeneration
                || nextWorkspace == null
                || !ReferenceEquals(nextWorkspace.LivePreviewIdentity, nextIdentity)
                || !nextWorkspace.CanActivateLivePreview
                || !_isStillActive(nextWorkspace))
                return;

            await nextWorkspace.SetLivePreviewStateAsync(true, generation);
            if (generation != ActivationGeneration
                || !ReferenceEquals(nextWorkspace.LivePreviewIdentity, nextIdentity)
                || !nextWorkspace.CanActivateLivePreview
                || !_isStillActive(nextWorkspace))
            {
                await nextWorkspace.SetLivePreviewStateAsync(false, ActivationGeneration);
                return;
            }

            _current = nextWorkspace;
            _currentIdentity = nextIdentity;
        }
        finally
        {
            _switchGate.Release();
        }
    }

    public Task DeactivateAndReleaseAsync(ILivePreviewWorkspace workspace)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Evicting an unrelated cached workspace must not invalidate an in-flight activation.
        if (ReferenceEquals(_requested, workspace))
        {
            _requested = null;
            _requestedIdentity = null;
            Interlocked.Increment(ref _activationGeneration);
        }
        return DeactivateAndReleaseCoreAsync(workspace);
    }

    public Task DeactivateIfIdentityAsync(object identity)
    {
        if (_disposed) return Task.CompletedTask;
        if (ReferenceEquals(_requestedIdentity, identity))
        {
            _requested = null;
            _requestedIdentity = null;
            Interlocked.Increment(ref _activationGeneration);
        }
        return DeactivateIfIdentityCoreAsync(identity);
    }

    private async Task DeactivateIfIdentityCoreAsync(object identity)
    {
        await _switchGate.WaitAsync();
        try
        {
            if (_current != null && ReferenceEquals(_currentIdentity, identity))
            {
                var workspace = _current;
                _current = null;
                _currentIdentity = null;
                await workspace.SetLivePreviewStateAsync(false, ActivationGeneration);
            }
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private async Task DeactivateAndReleaseCoreAsync(ILivePreviewWorkspace workspace)
    {
        await _switchGate.WaitAsync();
        try
        {
            if (ReferenceEquals(_current, workspace))
            {
                _current = null;
                _currentIdentity = null;
            }
            await workspace.SetLivePreviewStateAsync(false, ActivationGeneration);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        Interlocked.Increment(ref _activationGeneration);

        await _switchGate.WaitAsync();
        try
        {
            if (_current != null)
            {
                var workspace = _current;
                _current = null;
                _currentIdentity = null;
                await workspace.SetLivePreviewStateAsync(false, ActivationGeneration);
            }
        }
        finally
        {
            _switchGate.Release();
            _switchGate.Dispose();
        }
    }
}
