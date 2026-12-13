using System;
using Module.Agentrouter.Features.Claim;
using Module.Agentrouter.Features.Shortcuts;
using Xunit;

namespace Module.Agentrouter.Tests;

public sealed class LoginCellTests
{
    private static readonly DateTime Today =
        new(2026, 12, 13, 9, 30, 0, DateTimeKind.Local);

    private static LoginSnapshot Snapshot(bool success, bool verified, string localDate)
        => new(success, verified, success ? "✓ Login" : null, "detail",
            localDate, new DateTimeOffset(Today), null);

    [Fact]
    public void Symbol_NoResult_IsUnknownAndNotChecked()
    {
        Assert.Equal("—", LoginCell.Symbol(null, Today));
        Assert.False(LoginCell.IsCheckedToday(null, Today));
    }

    [Fact]
    public void Symbol_VerifiedSuccessToday_IsCheckMark()
    {
        var login = Snapshot(success: true, verified: true, localDate: "2026-12-13");

        Assert.Equal("✓", LoginCell.Symbol(login, Today));
        Assert.True(LoginCell.IsCheckedToday(login, Today));
    }

    [Fact]
    public void Symbol_VerifiedFailureToday_IsCrossAndNotChecked()
    {
        var login = Snapshot(success: false, verified: true, localDate: "2026-12-13");

        Assert.Equal("✗", LoginCell.Symbol(login, Today));
        Assert.False(LoginCell.IsCheckedToday(login, Today));
    }

    [Fact]
    public void Symbol_UnverifiedToday_IsUnknown()
    {
        var login = Snapshot(success: false, verified: false, localDate: "2026-12-13");

        Assert.Equal("—", LoginCell.Symbol(login, Today));
        Assert.False(LoginCell.IsCheckedToday(login, Today));
    }

    [Fact]
    public void Symbol_YesterdaysSuccess_IsNotTodaysCheck()
    {
        var login = Snapshot(success: true, verified: true, localDate: "2026-12-12");

        Assert.Equal("—", LoginCell.Symbol(login, Today));
        Assert.False(LoginCell.IsCheckedToday(login, Today));
    }
}
