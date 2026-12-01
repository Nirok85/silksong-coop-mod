using System;
using SilksongCoop.Core.Networking;

namespace SilksongCoop.Tests.TestHarness;

internal sealed class PairedTestTransport : IDisposable
{
    public MockNetworkTransport Host { get; }
    public MockNetworkTransport Client { get; }

    public PairedTestTransport(int latencyMs = 25)
    {
        (Host, Client) = MockNetworkTransport.CreatePair(latencyMs, useVirtualTime: true);
    }

    public void AdvanceDelivery(long milliseconds)
    {
        Host.CurrentVirtualTimeMs += milliseconds;
        Client.CurrentVirtualTimeMs += milliseconds;
        Host.PollEvents();
        Client.PollEvents();
    }

    public void Reconnect()
    {
        Host.Disconnect();
        Client.Connect("host");
    }

    public void Dispose()
    {
        Host.Dispose();
        Client.Dispose();
    }
}
