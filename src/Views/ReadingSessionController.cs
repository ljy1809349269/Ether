using Ether.Services;

namespace Ether.Views;

// One audio output shared by the main view, popover and subtitles. All calls originate on the UI dispatcher.
internal sealed class ReadingSessionController
{
    private static ReadingSessionController? _owner;
    public int Mode { get; private set; }

    static ReadingSessionController()
    {
        SpeechService.SpeakingStateChanged += active =>
        {
            if (!active) Reset();
        };
    }

    public void Begin(int mode)
    {
        Reset();
        _owner = this;
        Mode = mode;
    }

    public static void Reset()
    {
        if (_owner != null) _owner.Mode = 0;
        _owner = null;
    }
}
