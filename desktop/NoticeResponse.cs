namespace HyperFluent.Desktop;

// A missing reply after the pipe was verified cannot tell us whether authorization took effect.
internal sealed class NoticeResponse(int seconds, long started)
{
    private bool writing;
    internal void BeforeWrite() => writing = true;

    internal bool CanResume(long now, out int remaining)
    {
        remaining = seconds == 0 ? 0 : seconds - (int)((now - started) / 1000);
        return !writing && (seconds == 0 || remaining > 0);
    }
}
