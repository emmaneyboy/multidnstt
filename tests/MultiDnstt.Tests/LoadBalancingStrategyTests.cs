using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Models;
using MultiDnstt.Core.Proxy;
using Xunit;

namespace MultiDnstt.Tests;

public class LoadBalancingStrategyTests
{
    private static List<BalancerEndpoint> Endpoints(params int[] ids) =>
        ids.Select(id => new BalancerEndpoint(id, "127.0.0.1", 30000 + id)).ToList();

    [Fact]
    public void RoundRobin_CyclesThroughAllEndpoints()
    {
        var strategy = new RoundRobinStrategy();
        var endpoints = Endpoints(0, 1, 2);

        var firsts = Enumerable.Range(0, 6)
            .Select(_ => strategy.Order(endpoints)[0].CloneId)
            .ToList();

        // Every endpoint must be picked exactly twice over six selections.
        Assert.Equal(3, firsts.Distinct().Count());
        Assert.Equal(2, firsts.Count(id => id == 0));
        Assert.Equal(2, firsts.Count(id => id == 1));
        Assert.Equal(2, firsts.Count(id => id == 2));
    }

    [Fact]
    public void RoundRobin_ReturnsEveryEndpointEachRound()
    {
        var strategy = new RoundRobinStrategy();
        var endpoints = Endpoints(0, 1, 2, 3);

        var ordered = strategy.Order(endpoints);
        Assert.Equal(endpoints.Count, ordered.Count);
        Assert.Equal(endpoints.Select(e => e.CloneId).OrderBy(x => x), ordered.Select(e => e.CloneId).OrderBy(x => x));
    }

    [Fact]
    public void LeastConnections_PicksTheBusiestLast()
    {
        var endpoints = Endpoints(0, 1, 2);
        endpoints[0].ActiveConnections = 7;
        endpoints[1].ActiveConnections = 1;
        endpoints[2].ActiveConnections = 4;

        var ordered = new LeastConnectionsStrategy().Order(endpoints);

        Assert.Equal(new[] { 1, 2, 0 }, ordered.Select(e => e.CloneId).ToArray());
    }

    [Fact]
    public void Random_ReturnsAllEndpointsExactlyOnce()
    {
        var endpoints = Endpoints(0, 1, 2, 3, 4, 5);
        var ordered = new RandomStrategy().Order(endpoints);

        Assert.Equal(endpoints.Count, ordered.Count);
        Assert.Equal(endpoints.Select(e => e.CloneId).OrderBy(x => x), ordered.Select(e => e.CloneId).OrderBy(x => x));
    }

    [Fact]
    public void Factory_CreatesTheExpectedStrategy()
    {
        Assert.Equal("RoundRobin", LoadBalancingStrategyFactory.Create(LoadBalancingStrategy.RoundRobin).Name);
        Assert.Equal("LeastConnections", LoadBalancingStrategyFactory.Create(LoadBalancingStrategy.LeastConnections).Name);
        Assert.Equal("Random", LoadBalancingStrategyFactory.Create(LoadBalancingStrategy.Random).Name);
    }

    [Fact]
    public void ConnectionState_VocabularyMatchesTheSpecification()
    {
        var expected = new[]
        {
            "Stopped", "Starting", "Connecting", "Authenticating", "Connected", "Reconnecting",
            "Auth Failed", "DNS Failed", "SSH Failed", "Tunnel Failed", "Stopping",
        };

        var actual = Enum.GetValues<ConnectionState>()
            .Select(s => s.ToDisplayString())
            .ToArray();

        Assert.Equal(expected, actual);
    }
}
