using TouchCentre.Core;
using TouchCentre.App.Platform;

namespace TouchCentre.App;

internal sealed class WindowsGamepad : IGamepad
{
    private readonly ViGEmGamepad _vigem = new();

    public MacGamepad Dsu { get; } = new();

    public void Connect()
    {
        _vigem.Connect();
        try
        {
            Dsu.Connect();
        }
        catch
        {
            _vigem.Disconnect();
            throw;
        }
    }

    public void Submit(GamepadState state)
    {
        _vigem.Submit(state);
        Dsu.Submit(state);
    }

    public void Disconnect()
    {
        Dsu.Disconnect();
        _vigem.Disconnect();
    }
}