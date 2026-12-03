using MultiDnstt.Core.Configuration;

namespace MultiDnstt.Core.Proxy;

internal readonly record struct Socks5Timeouts(int NegotiationSeconds, int ChannelOpenSeconds)
{
    private const int ReplyGraceSeconds = 1;

    public TimeSpan Negotiation => TimeSpan.FromSeconds(NegotiationSeconds);

    public TimeSpan ChannelOpen => TimeSpan.FromSeconds(ChannelOpenSeconds);

    // The clone must have time to relay an SSH channel result after its own deadline.
    public TimeSpan UpstreamReply => ChannelOpen + TimeSpan.FromSeconds(ReplyGraceSeconds);

    public int ClientTimeoutMilliseconds(int upstreamAttempts)
    {
        var attempts = Math.Min(upstreamAttempts, CloneLimits.Maximum);
        var perAttempt = (long)NegotiationSeconds + ChannelOpenSeconds + ReplyGraceSeconds;
        var seconds = NegotiationSeconds + perAttempt * attempts + ReplyGraceSeconds;
        return (int)Math.Min(int.MaxValue, seconds * 1000);
    }

    public static Socks5Timeouts ForProfile(Profile profile) =>
        new(profile.LoadBalancer.ConnectTimeoutSeconds, profile.Timeouts.ConnectionTimeoutSeconds);
}
