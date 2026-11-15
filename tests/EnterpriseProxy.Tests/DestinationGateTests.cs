using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Data.Entities;
using EnterpriseProxy.Api.Proxy;

namespace EnterpriseProxy.Tests;

public class DestinationGateTests
{
    private static DestinationConfig Config(Guid id, int max) =>
        DestinationConfig.From(new Destination { Id = id, Name = "d", BaseUrl = "https://mock.internal/", MaxConcurrency = max });

    [Fact]
    public void ChangingTheLimit_DoesNotResetCallsAlreadyInFlight()
    {
        var gate = new DestinationGate();
        var id = Guid.NewGuid();
        var held = new List<IDisposable>();
        for (var i = 0; i < 3; i++)
        {
            held.Add(Assert.IsAssignableFrom<IDisposable>(gate.TryEnter(Config(id, 3))));
        }

        // the limit is raised to 4 while 3 calls are running: exactly one more may enter
        var extra = gate.TryEnter(Config(id, 4));
        Assert.NotNull(extra);
        Assert.Null(gate.TryEnter(Config(id, 4)));

        // lowering it below the running calls admits nobody until they finish
        Assert.Null(gate.TryEnter(Config(id, 2)));
        extra.Dispose();
        held.ForEach(h => h.Dispose());
        Assert.NotNull(gate.TryEnter(Config(id, 2)));
    }
}
