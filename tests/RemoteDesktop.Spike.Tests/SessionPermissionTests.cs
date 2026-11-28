using System.Drawing;
using RemoteDesktop.Transport;

namespace RemoteDesktop.Spike.Tests;

public sealed class SessionPermissionTests
{
    private sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
        public void Advance(TimeSpan elapsed) => Ticks += elapsed.Ticks;
    }

    [Fact]
    public void NetworkLossRetainsOnlySameClientPermissionForExactlyFiveMinutes()
    {
        var clock = new Clock();
        var permission = new SessionPermission(new Rectangle(-1920, 0, 1920, 1080), clock);
        var credentials = permission.Grant.Credentials;
        Assert.True(permission.Activate(credentials));
        Assert.False(permission.CanResume(credentials));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.False(permission.Expired);
        permission.Suspend();
        clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromTicks(1));
        Assert.True(permission.CanResume(credentials));
        Assert.False(permission.CanResume(credentials with { SessionId = "other" }));
        Assert.False(permission.CanResume(credentials with { Secret = new string('0', 64) }));
        Assert.False(permission.CanResume(credentials with { Secret = new string('x', 64) }));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.False(permission.CanResume(credentials));
        Assert.True(permission.Expired);
    }

    [Fact]
    public void RepeatedSuspensionAndFailedProofDoNotExtendTheWindow()
    {
        var clock = new Clock();
        var permission = new SessionPermission(new Rectangle(0, 0, 100, 100), clock);
        var credentials = permission.Grant.Credentials;
        permission.Activate(credentials);
        permission.Suspend();
        clock.Advance(TimeSpan.FromMinutes(4));
        permission.Suspend();
        Assert.False(permission.Activate(credentials with { Secret = "invalid" }));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(permission.Activate(credentials));
    }

    [Fact]
    public void RevokeInvalidatesActiveAndSuspendedCredentials()
    {
        foreach (bool active in new[] { false, true })
        {
            var permission = new SessionPermission(new Rectangle(0, 0, 100, 100));
            var credentials = permission.Grant.Credentials;
            if (active) Assert.True(permission.Activate(credentials));
            permission.Revoke();
            permission.Suspend();
            Assert.False(permission.Active);
            Assert.False(permission.Activate(credentials));
        }
    }
}
