using AlwaysRun.Services;
using Xunit;

namespace AlwaysRun.Tests.Services;

public sealed class BackoffPolicyTests
{
    [Fact]
    public void GetNextDelay_AppliesExponentialGrowthAndCapsAtMaxDelay()
    {
        var policy = new BackoffPolicy
        {
            InitialDelay = TimeSpan.FromSeconds(2),
            MaxDelay = TimeSpan.FromSeconds(10),
            Multiplier = 2.0
        };

        Assert.Equal(TimeSpan.FromSeconds(2), policy.GetNextDelay(0, addJitter: false));
        Assert.Equal(TimeSpan.FromSeconds(4), policy.GetNextDelay(1, addJitter: false));
        Assert.Equal(TimeSpan.FromSeconds(8), policy.GetNextDelay(2, addJitter: false));
        Assert.Equal(TimeSpan.FromSeconds(10), policy.GetNextDelay(3, addJitter: false));
        Assert.Equal(TimeSpan.FromSeconds(10), policy.GetNextDelay(10, addJitter: false));
    }

    [Fact]
    public void GetNextDelay_HonorsCustomDelayLongerThanMaxDelay()
    {
        var policy = new BackoffPolicy
        {
            MaxDelay = TimeSpan.FromMinutes(5)
        };

        var custom = TimeSpan.FromMinutes(15);
        Assert.Equal(custom, policy.GetNextDelay(0, addJitter: false, customInitialDelay: custom));
        Assert.Equal(custom, policy.GetNextDelay(4, addJitter: false, customInitialDelay: custom));
    }

    [Fact]
    public void GetNextDelay_NegativeAttemptCountTreatedAsZero()
    {
        var policy = new BackoffPolicy { InitialDelay = TimeSpan.FromSeconds(3) };
        Assert.Equal(TimeSpan.FromSeconds(3), policy.GetNextDelay(-5, addJitter: false));
    }

    [Fact]
    public void GetNextDelay_WithJitterStaysWithinExpectedBounds()
    {
        var policy = new BackoffPolicy
        {
            InitialDelay = TimeSpan.FromSeconds(10),
            MaxDelay = TimeSpan.FromSeconds(10),
            JitterPercentage = 0.1
        };

        for (var i = 0; i < 50; i++)
        {
            var delay = policy.GetNextDelay(0, addJitter: true);
            Assert.InRange(delay, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void ShouldResetAttempts_UsesTimeProviderThreshold()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var policy = new BackoffPolicy(clock)
        {
            HealthyResetThreshold = TimeSpan.FromSeconds(60)
        };

        var startTime = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(policy.ShouldResetAttempts(startTime));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(policy.ShouldResetAttempts(startTime));
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
