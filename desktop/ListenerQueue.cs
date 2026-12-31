namespace HyperFluent.Desktop;

// A listener can retire between a Thrift notification and its UI callback.
internal sealed class ListenerQueue(Action<Action> enqueue)
{
    private readonly Lock gate = new();
    private volatile bool closed;

    internal void Receive(Action parse)
    {
        lock (gate)
        {
            if (!closed) parse();
        }
    }

    internal void TryEnqueue(Action action) => enqueue(() =>
    {
        if (!closed) action();
    });

    internal void Close()
    {
        lock (gate) closed = true;
    }
}
