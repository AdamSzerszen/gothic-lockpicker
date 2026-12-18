using GothicLockpicker.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace GothicLockpicker.Input;

/// <summary>
/// <see cref="IInputSink"/> over <see cref="KeySender"/>: verifies the game has focus, presses the physical key
/// bound to the logical <see cref="GameKey"/>, then waits the configured after-press delay.
/// </summary>
public sealed class InputSink : IInputSink
{
    private readonly KeySender _sender;
    private readonly IGameWindow _window;
    private readonly Func<KeyBindingSet> _bindingsProvider;
    private readonly Func<int> _holdMsProvider;
    private readonly Func<int> _afterPressDelayMsProvider;
    private readonly ILogger? _logger;

    /// <param name="bindingsProvider">Evaluated on every press (Auto mode swaps bindings per lock from OCR).</param>
    /// <param name="holdMsProvider">Key hold time, e.g. <c>() =&gt; settings.KeyHoldMs</c>.</param>
    /// <param name="afterPressDelayMsProvider">Pause after the release, e.g. <c>() =&gt; settings.MoveDelayMs</c>.</param>
    public InputSink(
        KeySender sender,
        IGameWindow window,
        Func<KeyBindingSet> bindingsProvider,
        Func<int> holdMsProvider,
        Func<int> afterPressDelayMsProvider,
        ILogger? logger = null)
    {
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _bindingsProvider = bindingsProvider ?? throw new ArgumentNullException(nameof(bindingsProvider));
        _holdMsProvider = holdMsProvider ?? throw new ArgumentNullException(nameof(holdMsProvider));
        _afterPressDelayMsProvider = afterPressDelayMsProvider ?? throw new ArgumentNullException(nameof(afterPressDelayMsProvider));
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task PressAsync(GameKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!_window.IsForeground())
        {
            _logger?.LogDebug("Not pressing {GameKey}: game window is not in the foreground", key);
            throw new GameNotFocusedException();
        }

        var binding = _bindingsProvider().Get(key);
        var hold = Math.Max(0, _holdMsProvider());
        _logger?.LogDebug("Press {GameKey} -> {Key} (scan 0x{Scan:X2}{Ext}, hold {Hold} ms)",
            key, binding.DisplayName, binding.ScanCode, binding.Extended ? " ext" : "", hold);

        await _sender.PressAsync(binding, hold, ct).ConfigureAwait(false);

        var delay = _afterPressDelayMsProvider();
        if (delay > 0)
            await Task.Delay(delay, ct).ConfigureAwait(false);
    }
}
