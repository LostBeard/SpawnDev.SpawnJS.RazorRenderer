using Microsoft.AspNetCore.Components;

namespace SpawnDev.SpawnJS.RazorRenderer;

/// <summary>
/// The dispatcher of a single-threaded .NET WebAssembly runtime, as Blazor WebAssembly's own (its <c>NullDispatcher</c>):
/// there is one thread, so every caller already has access and work runs inline. <see cref="SpawnDomRenderer"/> uses it
/// when it is created in the browser with no <see cref="SynchronizationContext"/> (the single-threaded runtime; Blazor
/// makes the same test), so <c>StateHasChanged()</c> from a native SpawnJS event callback works as it does under Blazor
/// instead of throwing "The current thread is not associated with the Dispatcher" (Lore, SpawnGen Studio: a canvas pointer
/// handler and a drop handler).
/// </summary>
/// <remarks>
/// One deliberate difference from Blazor's: a work item that throws gives a FAULTED task instead of throwing to the caller.
/// The common caller is a fire-and-forget <c>_ = InvokeAsync(...)</c> inside a JS callback, and an exception escaping a JS
/// callback exits the WASM runtime; an awaiting caller sees the same exception either way.
/// </remarks>
internal sealed class SingleThreadDispatcher : Dispatcher
{
    /// <inheritdoc/>
    public override bool CheckAccess() => true;

    /// <inheritdoc/>
    public override Task InvokeAsync(Action workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        try { workItem(); return Task.CompletedTask; }
        catch (Exception ex) { return Task.FromException(ex); }
    }

    /// <inheritdoc/>
    public override Task InvokeAsync(Func<Task> workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        try { return workItem(); }
        catch (Exception ex) { return Task.FromException(ex); }
    }

    /// <inheritdoc/>
    public override Task<TResult> InvokeAsync<TResult>(Func<TResult> workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        try { return Task.FromResult(workItem()); }
        catch (Exception ex) { return Task.FromException<TResult>(ex); }
    }

    /// <inheritdoc/>
    public override Task<TResult> InvokeAsync<TResult>(Func<Task<TResult>> workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        try { return workItem(); }
        catch (Exception ex) { return Task.FromException<TResult>(ex); }
    }
}
