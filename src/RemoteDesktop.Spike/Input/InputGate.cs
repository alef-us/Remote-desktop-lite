namespace RemoteDesktop.Spike.Input;

/// <summary>Local permission for synthetic input. Closed by default; closing never re-opens automatically.</summary>
public sealed class InputGate
{
    private volatile bool _open;

    public bool IsOpen => _open;

    public event Action<bool>? Changed;

    public void Open() => Set(true);

    public void Close() => Set(false);

    private void Set(bool value)
    {
        if (_open == value) return;
        _open = value;
        Changed?.Invoke(value);
    }
}
