namespace HyperFluent.Desktop;

internal sealed class ComputerDetailsAccess
{
    internal bool Enabled { get; private set; }
    private bool readDisks;

    internal void Confirm(bool includeDisks)
    {
        Enabled = true;
        readDisks = includeDisks;
    }

    internal void Reset() => Enabled = readDisks = false;

    // Consume before the first await. A failed or interrupted query must not
    // transfer permission for a disk read to a subsequent refresh.
    internal bool TakeDiskRequest()
    {
        bool requested = Enabled && readDisks;
        readDisks = false;
        return requested;
    }
}
